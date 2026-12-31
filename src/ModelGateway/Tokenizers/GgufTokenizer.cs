using System.Net.Http.Json;
using System.Text;
using System.Text.RegularExpressions;
using CognitiveRp.Kernel.Abstractions.ModelGateway;
using CognitiveRp.ModelGateway.Serialization;

namespace CognitiveRp.ModelGateway.Tokenizers;

/// <summary>
/// Tier-2 tokenizer supporting:
/// (a) Self-contained GGUF v1/v2/v3 binary header metadata parsing (tokens, merges, token_type, scores), and/or
/// (b) llama-server POST /tokenize HTTP endpoint with bounded in-memory LRU caching.
/// </summary>
public sealed class GgufTokenizer : ITokenCounter
{
    private const uint GgufMagic = 0x46554747; // "GGUF" little-endian
    private static readonly char[] ByteToUnicodeTable = BuildByteToUnicodeTable();
    private static readonly Regex Gpt2SplitRegex = new(
        @"(?i:'s|'t|'re|'ve|'m|'ll|'d)|[^\r\n\p{L}\p{N}]?\p{L}+|\p{N}| ?[^\s\p{L}\p{N}]+[\r\n]*|\s*[\r\n]+|\s+(?!\S)|\s+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly string? _modelType;
    private readonly string[] _tokens;
    private readonly int[] _tokenTypes;
    private readonly float[] _scores;
    private readonly Dictionary<string, int> _vocab;
    private readonly Dictionary<(string Left, string Right), int> _merges;

    private readonly HttpClient? _httpClient;
    private readonly Uri? _tokenizeEndpoint;
    private readonly int _lruCapacity;
    private readonly object _lruLock = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, int[] Tokens)>> _lruMap = new(StringComparer.Ordinal);
    private readonly LinkedList<(string Key, int[] Tokens)> _lruList = new();

    private GgufTokenizer(
        string? modelType,
        string[] tokens,
        int[] tokenTypes,
        float[] scores,
        Dictionary<string, int> vocab,
        Dictionary<(string Left, string Right), int> merges,
        HttpClient? httpClient,
        Uri? tokenizeEndpoint,
        int lruCapacity)
    {
        _modelType = modelType;
        _tokens = tokens;
        _tokenTypes = tokenTypes;
        _scores = scores;
        _vocab = vocab;
        _merges = merges;
        _httpClient = httpClient;
        _tokenizeEndpoint = tokenizeEndpoint;
        _lruCapacity = Math.Max(64, lruCapacity);
    }

    public string? ModelType => _modelType;
    public int VocabSize => _tokens.Length;
    public int MergeCount => _merges.Count;
    public IReadOnlyList<string> Tokens => _tokens;
    public IReadOnlyList<int> TokenTypes => _tokenTypes;

    public static GgufTokenizer FromFile(string ggufPath, int lruCapacity = 4096)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ggufPath);
        using var stream = File.OpenRead(ggufPath);
        return FromStream(stream, lruCapacity);
    }

    public static GgufTokenizer FromStream(Stream stream, int lruCapacity = 4096)
    {
        ArgumentNullException.ThrowIfNull(stream);
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);

        uint magic = reader.ReadUInt32();
        if (magic != GgufMagic)
        {
            throw new InvalidDataException($"Invalid GGUF magic: 0x{magic:X8}. Expected 0x{GgufMagic:X8}.");
        }

        uint version = reader.ReadUInt32();
        if (version is < 1 or > 3)
        {
            throw new InvalidDataException($"Unsupported GGUF version: {version}.");
        }

        ulong tensorCount = version == 1 ? reader.ReadUInt32() : reader.ReadUInt64();
        _ = tensorCount;
        ulong metadataCount = version == 1 ? reader.ReadUInt32() : reader.ReadUInt64();

        string? modelType = null;
        string[] tokens = [];
        string[] rawMerges = [];
        int[] tokenTypes = [];
        float[] scores = [];

        for (ulong i = 0; i < metadataCount; i++)
        {
            string key = ReadGgufString(reader, version);
            uint valueType = reader.ReadUInt32();

            switch (key)
            {
                case "tokenizer.ggml.model" when valueType == 8:
                    modelType = ReadGgufString(reader, version);
                    break;

                case "tokenizer.ggml.tokens" when valueType == 9:
                    tokens = ReadGgufStringArray(reader, version);
                    break;

                case "tokenizer.ggml.merges" when valueType == 9:
                    rawMerges = ReadGgufStringArray(reader, version);
                    break;

                case "tokenizer.ggml.token_type" when valueType == 9:
                    tokenTypes = ReadGgufInt32Array(reader, version);
                    break;

                case "tokenizer.ggml.scores" when valueType == 9:
                    scores = ReadGgufFloat32Array(reader, version);
                    break;

                default:
                    SkipGgufValue(reader, version, valueType);
                    break;
            }
        }

        var vocab = new Dictionary<string, int>(tokens.Length, StringComparer.Ordinal);
        for (int i = 0; i < tokens.Length; i++)
        {
            vocab.TryAdd(tokens[i], i);
        }

        var merges = new Dictionary<(string Left, string Right), int>(rawMerges.Length);
        for (int i = 0; i < rawMerges.Length; i++)
        {
            string line = rawMerges[i];
            int sep = line.IndexOf(' ');
            if (sep > 0 && sep < line.Length - 1)
            {
                merges.TryAdd((line[..sep], line[(sep + 1)..]), i);
            }
        }

        return new GgufTokenizer(
            modelType,
            tokens,
            tokenTypes,
            scores,
            vocab,
            merges,
            httpClient: null,
            tokenizeEndpoint: null,
            lruCapacity);
    }

    public static GgufTokenizer FromLlamaServer(HttpClient httpClient, Uri baseUri, int lruCapacity = 4096)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(baseUri);

        var endpoint = new Uri(baseUri, "/tokenize");
        return new GgufTokenizer(
            modelType: "llama-server",
            tokens: [],
            tokenTypes: [],
            scores: [],
            vocab: new Dictionary<string, int>(StringComparer.Ordinal),
            merges: new Dictionary<(string Left, string Right), int>(),
            httpClient: httpClient,
            tokenizeEndpoint: endpoint,
            lruCapacity: lruCapacity);
    }

    public int[] Encode(ReadOnlySpan<char> text)
    {
        if (text.IsEmpty)
        {
            return [];
        }

        string key = text.ToString();
        if (TryGetCached(key, out int[]? cached))
        {
            return cached;
        }

        int[] result;
        if (_tokens.Length > 0)
        {
            result = _merges.Count > 0 ? EncodeBpeLocal(key) : EncodeUnigramLocal(key);
        }
        else if (_httpClient is not null && _tokenizeEndpoint is not null)
        {
            result = QueryLlamaServerSync(key);
        }
        else
        {
            throw new InvalidOperationException("GgufTokenizer has neither GGUF metadata nor a llama-server endpoint configured.");
        }

        PutCache(key, result);
        return result;
    }

    public async Task<int[]> EncodeAsync(string text, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length == 0)
        {
            return [];
        }

        if (TryGetCached(text, out int[]? cached))
        {
            return cached;
        }

        int[] result;
        if (_tokens.Length > 0)
        {
            result = _merges.Count > 0 ? EncodeBpeLocal(text) : EncodeUnigramLocal(text);
        }
        else if (_httpClient is not null && _tokenizeEndpoint is not null)
        {
            result = await QueryLlamaServerAsync(text, ct).ConfigureAwait(false);
        }
        else
        {
            throw new InvalidOperationException("GgufTokenizer has neither GGUF metadata nor a llama-server endpoint configured.");
        }

        PutCache(text, result);
        return result;
    }

    public int CountTokens(ReadOnlySpan<char> text) => Encode(text).Length;

    public bool AssertNoBoundaryMerge(string userPureTail, string tier2Head)
    {
        ArgumentNullException.ThrowIfNull(userPureTail);
        ArgumentNullException.ThrowIfNull(tier2Head);

        int[] uTokens = Encode(userPureTail.AsSpan());
        int[] t2Tokens = Encode(tier2Head.AsSpan());
        int[] combined = Encode(string.Concat(userPureTail, tier2Head).AsSpan());

        if (combined.Length != uTokens.Length + t2Tokens.Length)
        {
            return false;
        }

        return combined.AsSpan(0, uTokens.Length).SequenceEqual(uTokens)
            && combined.AsSpan(uTokens.Length).SequenceEqual(t2Tokens);
    }

    private int[] EncodeBpeLocal(string text)
    {
        bool isByteLevel = string.Equals(_modelType, "gpt2", StringComparison.OrdinalIgnoreCase)
            || _vocab.ContainsKey("\u0120")
            || _vocab.ContainsKey("\u010A");

        var output = new List<int>(Math.Max(8, text.Length / 2));
        var pieces = isByteLevel ? SplitGpt2(text) : [text.Replace(' ', '\u2581')];

        foreach (var rawPiece in pieces)
        {
            string piece = isByteLevel ? EncodeBytesToUnicode(rawPiece) : rawPiece;
            if (_vocab.TryGetValue(piece, out int directId))
            {
                output.Add(directId);
                continue;
            }

            var symbols = new List<string>(piece.Length);
            for (int i = 0; i < piece.Length;)
            {
                if (char.IsHighSurrogate(piece[i]) && i + 1 < piece.Length && char.IsLowSurrogate(piece[i + 1]))
                {
                    symbols.Add(piece.Substring(i, 2));
                    i += 2;
                }
                else
                {
                    symbols.Add(piece.Substring(i, 1));
                    i += 1;
                }
            }

            while (symbols.Count > 1)
            {
                int bestRank = int.MaxValue;
                string? bestLeft = null;
                string? bestRight = null;

                for (int i = 0; i < symbols.Count - 1; i++)
                {
                    var pair = (symbols[i], symbols[i + 1]);
                    if (_merges.TryGetValue(pair, out int rank) && rank < bestRank)
                    {
                        bestRank = rank;
                        bestLeft = pair.Item1;
                        bestRight = pair.Item2;
                    }
                }

                if (bestLeft is null || bestRight is null)
                {
                    break;
                }

                string merged = string.Concat(bestLeft, bestRight);
                var next = new List<string>(symbols.Count);
                for (int i = 0; i < symbols.Count;)
                {
                    if (i < symbols.Count - 1
                        && string.Equals(symbols[i], bestLeft, StringComparison.Ordinal)
                        && string.Equals(symbols[i + 1], bestRight, StringComparison.Ordinal))
                    {
                        next.Add(merged);
                        i += 2;
                    }
                    else
                    {
                        next.Add(symbols[i]);
                        i += 1;
                    }
                }

                symbols = next;
            }

            foreach (var sym in symbols)
            {
                if (_vocab.TryGetValue(sym, out int id))
                {
                    output.Add(id);
                }
                else
                {
                    EmitByteFallback(sym, output);
                }
            }
        }

        return [.. output];
    }

    private int[] EncodeUnigramLocal(string text)
    {
        string normalized = text.Replace(' ', '\u2581');
        int n = normalized.Length;
        var bestScore = new double[n + 1];
        var backPtr = new int[n + 1];
        var bestToken = new int[n + 1];

        Array.Fill(bestScore, double.NegativeInfinity);
        bestScore[0] = 0.0;

        for (int i = 0; i < n; i++)
        {
            if (double.IsNegativeInfinity(bestScore[i]))
            {
                continue;
            }

            int maxLen = Math.Min(32, n - i);
            bool matched = false;
            for (int len = 1; len <= maxLen; len++)
            {
                string sub = normalized.Substring(i, len);
                if (_vocab.TryGetValue(sub, out int id))
                {
                    double score = (id < _scores.Length ? _scores[id] : -1.0) - 0.1;
                    double cand = bestScore[i] + score;
                    if (cand > bestScore[i + len])
                    {
                        bestScore[i + len] = cand;
                        backPtr[i + len] = i;
                        bestToken[i + len] = id;
                        matched = true;
                    }
                }
            }

            if (!matched && double.IsNegativeInfinity(bestScore[i + 1]))
            {
                bestScore[i + 1] = bestScore[i] - 100.0;
                backPtr[i + 1] = i;
                bestToken[i + 1] = -1;
            }
        }

        var revIds = new List<int>();
        int cur = n;
        while (cur > 0)
        {
            int prev = backPtr[cur];
            int tid = bestToken[cur];
            if (tid >= 0)
            {
                revIds.Add(tid);
            }
            else
            {
                var bytes = Encoding.UTF8.GetBytes(normalized[prev..cur]);
                for (int b = bytes.Length - 1; b >= 0; b--)
                {
                    string hex = $"<0x{bytes[b]:X2}>";
                    revIds.Add(_vocab.TryGetValue(hex, out int byteId) ? byteId : 0);
                }
            }

            cur = prev;
        }

        revIds.Reverse();
        return [.. revIds];
    }

    private void EmitByteFallback(string sym, List<int> output)
    {
        foreach (byte b in Encoding.UTF8.GetBytes(sym))
        {
            string hex = $"<0x{b:X2}>";
            if (_vocab.TryGetValue(hex, out int byteId))
            {
                output.Add(byteId);
            }
        }
    }

    private int[] QueryLlamaServerSync(string text)
        => QueryLlamaServerAsync(text, CancellationToken.None).ConfigureAwait(false).GetAwaiter().GetResult();

    private async Task<int[]> QueryLlamaServerAsync(string text, CancellationToken ct)
    {
        var req = new LlamaTokenizeRequestDto(text, AddSpecial: false);
        using var content = new StringContent(
            ModelGatewayJsonContext.SerializeDeterministic(req, ModelGatewayJsonContext.Deterministic.LlamaTokenizeRequestDto),
            Encoding.UTF8,
            "application/json");
        using var response = await _httpClient!.PostAsync(_tokenizeEndpoint!, content, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var dto = await response.Content.ReadFromJsonAsync(
            ModelGatewayJsonContext.Default.LlamaTokenizeResponseDto,
            ct).ConfigureAwait(false);
        return dto?.Tokens ?? [];
    }

    private bool TryGetCached(string key, out int[] tokens)
    {
        lock (_lruLock)
        {
            if (_lruMap.TryGetValue(key, out var node))
            {
                _lruList.Remove(node);
                _lruList.AddFirst(node);
                tokens = node.Value.Tokens;
                return true;
            }
        }

        tokens = [];
        return false;
    }

    private void PutCache(string key, int[] tokens)
    {
        lock (_lruLock)
        {
            if (_lruMap.TryGetValue(key, out var existing))
            {
                existing.Value = (key, tokens);
                _lruList.Remove(existing);
                _lruList.AddFirst(existing);
                return;
            }

            if (_lruMap.Count >= _lruCapacity && _lruList.Last is { } oldest)
            {
                _lruList.RemoveLast();
                _lruMap.Remove(oldest.Value.Key);
            }

            var node = new LinkedListNode<(string Key, int[] Tokens)>((key, tokens));
            _lruList.AddFirst(node);
            _lruMap[key] = node;
        }
    }

    private static List<string> SplitGpt2(string text)
    {
        var result = new List<string>();
        foreach (Match m in Gpt2SplitRegex.Matches(text))
        {
            if (m.Length > 0)
            {
                result.Add(m.Value);
            }
        }

        return result;
    }

    private static string EncodeBytesToUnicode(string piece)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(piece);
        return string.Create(utf8.Length, utf8, static (chars, bytes) =>
        {
            for (int i = 0; i < bytes.Length; i++)
            {
                chars[i] = ByteToUnicodeTable[bytes[i]];
            }
        });
    }

    private static char[] BuildByteToUnicodeTable()
    {
        var table = new char[256];
        var mapped = new bool[256];

        for (int b = '!'; b <= '~'; b++) { table[b] = (char)b; mapped[b] = true; }
        for (int b = 0xA1; b <= 0xAC; b++) { table[b] = (char)b; mapped[b] = true; }
        for (int b = 0xAE; b <= 0xFF; b++) { table[b] = (char)b; mapped[b] = true; }

        int extra = 256;
        for (int b = 0; b < 256; b++)
        {
            if (!mapped[b])
            {
                table[b] = (char)extra++;
            }
        }

        return table;
    }

    private static string ReadGgufString(BinaryReader reader, uint version)
    {
        ulong len = version == 1 ? reader.ReadUInt32() : reader.ReadUInt64();
        if (len == 0)
        {
            return string.Empty;
        }

        if (len > int.MaxValue)
        {
            throw new InvalidDataException($"GGUF string length exceeds int.MaxValue: {len}.");
        }

        byte[] bytes = reader.ReadBytes((int)len);
        return Encoding.UTF8.GetString(bytes);
    }

    private static string[] ReadGgufStringArray(BinaryReader reader, uint version)
    {
        uint elemType = reader.ReadUInt32();
        ulong count = version == 1 ? reader.ReadUInt32() : reader.ReadUInt64();
        if (elemType != 8)
        {
            SkipGgufArrayElements(reader, version, elemType, count);
            return [];
        }

        var result = new string[count];
        for (ulong i = 0; i < count; i++)
        {
            result[i] = ReadGgufString(reader, version);
        }

        return result;
    }

    private static int[] ReadGgufInt32Array(BinaryReader reader, uint version)
    {
        uint elemType = reader.ReadUInt32();
        ulong count = version == 1 ? reader.ReadUInt32() : reader.ReadUInt64();
        if (elemType is not (4 or 5))
        {
            SkipGgufArrayElements(reader, version, elemType, count);
            return [];
        }

        var result = new int[count];
        for (ulong i = 0; i < count; i++)
        {
            result[i] = elemType == 5 ? reader.ReadInt32() : unchecked((int)reader.ReadUInt32());
        }

        return result;
    }

    private static float[] ReadGgufFloat32Array(BinaryReader reader, uint version)
    {
        uint elemType = reader.ReadUInt32();
        ulong count = version == 1 ? reader.ReadUInt32() : reader.ReadUInt64();
        if (elemType != 6)
        {
            SkipGgufArrayElements(reader, version, elemType, count);
            return [];
        }

        var result = new float[count];
        for (ulong i = 0; i < count; i++)
        {
            result[i] = reader.ReadSingle();
        }

        return result;
    }

    private static void SkipGgufValue(BinaryReader reader, uint version, uint valueType)
    {
        switch (valueType)
        {
            case 0 or 1 or 7: // UINT8, INT8, BOOL
                reader.ReadByte();
                break;
            case 2 or 3: // UINT16, INT16
                reader.ReadBytes(2);
                break;
            case 4 or 5 or 6: // UINT32, INT32, FLOAT32
                reader.ReadBytes(4);
                break;
            case 8: // STRING
                _ = ReadGgufString(reader, version);
                break;
            case 9: // ARRAY
                uint elemType = reader.ReadUInt32();
                ulong count = version == 1 ? reader.ReadUInt32() : reader.ReadUInt64();
                SkipGgufArrayElements(reader, version, elemType, count);
                break;
            case 10 or 11 or 12: // UINT64, INT64, FLOAT64
                reader.ReadBytes(8);
                break;
            default:
                throw new InvalidDataException($"Unknown GGUF metadata value type: {valueType}.");
        }
    }

    private static void SkipGgufArrayElements(BinaryReader reader, uint version, uint elemType, ulong count)
    {
        for (ulong i = 0; i < count; i++)
        {
            SkipGgufValue(reader, version, elemType);
        }
    }
}
