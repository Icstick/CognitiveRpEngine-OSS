using System.Buffers.Binary;
using System.Numerics;
using System.Text;

namespace CognitiveRp.Kernel.Primitives;

public static class Fnv1a32
{
    private const uint OffsetBasis = 2166136261u;
    private const uint Prime = 16777619u;

    public static uint Hash(ReadOnlySpan<byte> data)
    {
        uint hash = OffsetBasis;
        foreach (byte b in data)
        {
            hash ^= b;
            hash *= Prime;
        }
        return hash;
    }

    public static uint Hash(ReadOnlySpan<char> text)
    {
        uint hash = OffsetBasis;
        foreach (char c in text)
        {
            hash ^= (byte)(c & 0xFF);
            hash *= Prime;
            hash ^= (byte)(c >> 8);
            hash *= Prime;
        }
        return hash;
    }

    public static uint HashNormalizedQuery(ReadOnlySpan<char> query)
    {
        uint hash = OffsetBasis;
        bool lastWasSpace = true;
        foreach (char raw in query)
        {
            if (char.IsWhiteSpace(raw))
            {
                if (!lastWasSpace)
                {
                    hash ^= (byte)' ';
                    hash *= Prime;
                    lastWasSpace = true;
                }
                continue;
            }

            char c = char.ToLowerInvariant(raw);
            hash ^= (byte)(c & 0xFF);
            hash *= Prime;
            hash ^= (byte)(c >> 8);
            hash *= Prime;
            lastWasSpace = false;
        }
        return hash;
    }
}

/// <summary>
/// Self-contained C# 14 standard BLAKE3 (256-bit) cryptographic hasher.
/// Matches the official BLAKE3 test vectors (IV, 64B blocks, 1024B chunks, binary Merkle tree).
/// </summary>
public static class Blake3Hasher
{
    private const int OutLen = 32;
    private const int BlockLen = 64;
    private const int ChunkLen = 1024;

    private const uint ChunkStart = 1u << 0;
    private const uint ChunkEnd = 1u << 1;
    private const uint Parent = 1u << 2;
    private const uint Root = 1u << 3;

    private static readonly uint[] Iv =
    [
        0x6A09E667u, 0xBB67AE85u, 0x3C6EF372u, 0xA54FF53Au,
        0x510E527Fu, 0x9B05688Cu, 0x1F83D9ABu, 0x5BE0CD19u
    ];

    private static readonly int[] MsgPerm = [2, 6, 3, 10, 7, 0, 4, 13, 1, 11, 12, 5, 9, 14, 15, 8];

    public static byte[] Hash(ReadOnlySpan<byte> input)
    {
        var result = new byte[OutLen];
        Hash(input, result);
        return result;
    }

    public static void Hash(ReadOnlySpan<byte> input, Span<byte> destination)
    {
        if (destination.Length < OutLen)
        {
            throw new ArgumentException("Destination buffer must be at least 32 bytes.", nameof(destination));
        }

        if (input.Length <= ChunkLen)
        {
            Output rootOut = HashSingleChunk(input, chunkCounter: 0, extraFlags: Root);
            WriteRootBytes(rootOut, destination[..OutLen]);
            return;
        }

        Span<uint> cvStack = stackalloc uint[54 * 8];
        Span<uint> newCv = stackalloc uint[8];
        int stackCount = 0;
        ulong chunkCounter = 0;
        int offset = 0;

        while (offset < input.Length)
        {
            int take = Math.Min(ChunkLen, input.Length - offset);
            ReadOnlySpan<byte> chunk = input.Slice(offset, take);
            offset += take;

            bool isLast = offset == input.Length;
            Output chunkOut = HashSingleChunk(chunk, chunkCounter, extraFlags: 0);

            if (isLast && stackCount == 0)
            {
                Output finalRoot = HashSingleChunk(chunk, chunkCounter, extraFlags: Root);
                WriteRootBytes(finalRoot, destination[..OutLen]);
                return;
            }

            ChainingValue(chunkOut, newCv);

            ulong totalChunks = chunkCounter + 1;
            if (!isLast)
            {
                while ((totalChunks & 1) == 0 && stackCount > 0)
                {
                    stackCount--;
                    Span<uint> leftCv = cvStack.Slice(stackCount * 8, 8);
                    Output parentOut = ParentOutput(leftCv, newCv, Iv, flags: 0);
                    ChainingValue(parentOut, newCv);
                    totalChunks >>= 1;
                }
                newCv.CopyTo(cvStack.Slice(stackCount * 8, 8));
                stackCount++;
            }
            else
            {
                while (stackCount > 1)
                {
                    stackCount--;
                    Span<uint> leftCv = cvStack.Slice(stackCount * 8, 8);
                    Output parentOut = ParentOutput(leftCv, newCv, Iv, flags: 0);
                    ChainingValue(parentOut, newCv);
                }

                if (stackCount == 1)
                {
                    Span<uint> leftCv = cvStack[..8];
                    Output rootOut = ParentOutput(leftCv, newCv, Iv, flags: Root);
                    WriteRootBytes(rootOut, destination[..OutLen]);
                }
                else
                {
                    Output rootOut = HashSingleChunk(chunk, chunkCounter, extraFlags: Root);
                    WriteRootBytes(rootOut, destination[..OutLen]);
                }
                return;
            }

            chunkCounter++;
        }
    }

    public static string HashHex(ReadOnlySpan<byte> input)
    {
        Span<byte> bytes = stackalloc byte[OutLen];
        Hash(input, bytes);
        return Convert.ToHexStringLower(bytes);
    }

    public static string HashHex(string text)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(text);
        return HashHex(utf8);
    }

    public static string HashHex16(string text)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(text);
        Span<byte> bytes = stackalloc byte[OutLen];
        Hash(utf8, bytes);
        return Convert.ToHexStringLower(bytes[..8]);
    }

    public static string HashHex16(ReadOnlySpan<byte> input)
    {
        Span<byte> bytes = stackalloc byte[OutLen];
        Hash(input, bytes);
        return Convert.ToHexStringLower(bytes[..8]);
    }

    private readonly struct Output(
        uint[] inputChainingValue,
        uint[] blockWords,
        ulong counter,
        uint blockLen,
        uint flags)
    {
        public readonly uint[] InputChainingValue = inputChainingValue;
        public readonly uint[] BlockWords = blockWords;
        public readonly ulong Counter = counter;
        public readonly uint BlockLen = blockLen;
        public readonly uint Flags = flags;
    }

    private static Output HashSingleChunk(ReadOnlySpan<byte> chunk, ulong chunkCounter, uint extraFlags)
    {
        uint[] cv = (uint[])Iv.Clone();
        if (chunk.IsEmpty)
        {
            var emptyWords = new uint[16];
            return new Output(cv, emptyWords, chunkCounter, 0, ChunkStart | ChunkEnd | extraFlags);
        }

        int numBlocks = (chunk.Length + BlockLen - 1) / BlockLen;
        int offset = 0;
        Span<uint> compressed = stackalloc uint[16];
        for (int b = 0; b < numBlocks; b++)
        {
            int blockSize = Math.Min(BlockLen, chunk.Length - offset);
            ReadOnlySpan<byte> block = chunk.Slice(offset, blockSize);
            offset += blockSize;

            uint[] words = WordsFromBlock(block);
            uint flags = 0;
            if (b == 0)
            {
                flags |= ChunkStart;
            }
            if (b == numBlocks - 1)
            {
                flags |= ChunkEnd | extraFlags;
                return new Output(cv, words, chunkCounter, (uint)blockSize, flags);
            }

            Compress(cv, words, chunkCounter, (uint)blockSize, flags, compressed);
            compressed[..8].CopyTo(cv);
        }

        throw new InvalidOperationException("Unreachable BLAKE3 chunk termination.");
    }

    private static Output ParentOutput(ReadOnlySpan<uint> leftCv, ReadOnlySpan<uint> rightCv, uint[] keyWords, uint flags)
    {
        var blockWords = new uint[16];
        for (int i = 0; i < 8; i++)
        {
            blockWords[i] = leftCv[i];
            blockWords[8 + i] = rightCv[i];
        }
        return new Output((uint[])keyWords.Clone(), blockWords, 0, BlockLen, Parent | flags);
    }

    private static void ChainingValue(in Output output, Span<uint> dest)
    {
        Span<uint> compressed = stackalloc uint[16];
        Compress(output.InputChainingValue, output.BlockWords, output.Counter, output.BlockLen, output.Flags, compressed);
        compressed[..8].CopyTo(dest);
    }

    private static void WriteRootBytes(in Output output, Span<byte> dest)
    {
        Span<uint> compressed = stackalloc uint[16];
        Compress(output.InputChainingValue, output.BlockWords, output.Counter, output.BlockLen, output.Flags, compressed);
        for (int i = 0; i < 8; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(dest.Slice(i * 4, 4), compressed[i]);
        }
    }

    private static uint[] WordsFromBlock(ReadOnlySpan<byte> block)
    {
        Span<byte> padded = stackalloc byte[BlockLen];
        padded.Clear();
        block.CopyTo(padded);
        var words = new uint[16];
        for (int i = 0; i < 16; i++)
        {
            words[i] = BinaryPrimitives.ReadUInt32LittleEndian(padded.Slice(i * 4, 4));
        }
        return words;
    }

    private static void Compress(
        ReadOnlySpan<uint> cv,
        ReadOnlySpan<uint> blockWords,
        ulong counter,
        uint blockLen,
        uint flags,
        Span<uint> output)
    {
        Span<uint> s = stackalloc uint[16];
        for (int i = 0; i < 8; i++) s[i] = cv[i];
        s[8] = Iv[0];
        s[9] = Iv[1];
        s[10] = Iv[2];
        s[11] = Iv[3];
        s[12] = (uint)counter;
        s[13] = (uint)(counter >> 32);
        s[14] = blockLen;
        s[15] = flags;

        Span<uint> m = stackalloc uint[16];
        blockWords.CopyTo(m);
        Span<uint> nextM = stackalloc uint[16];

        for (int round = 0; round < 7; round++)
        {
            Round(s, m);
            if (round < 6)
            {
                for (int i = 0; i < 16; i++)
                {
                    nextM[i] = m[MsgPerm[i]];
                }
                nextM.CopyTo(m);
            }
        }

        for (int i = 0; i < 8; i++)
        {
            output[i] = s[i] ^ s[i + 8];
            output[i + 8] = s[i + 8] ^ cv[i];
        }
    }

    private static void Round(Span<uint> s, ReadOnlySpan<uint> m)
    {
        G(s, 0, 4, 8, 12, m[0], m[1]);
        G(s, 1, 5, 9, 13, m[2], m[3]);
        G(s, 2, 6, 10, 14, m[4], m[5]);
        G(s, 3, 7, 11, 15, m[6], m[7]);

        G(s, 0, 5, 10, 15, m[8], m[9]);
        G(s, 1, 6, 11, 12, m[10], m[11]);
        G(s, 2, 7, 8, 13, m[12], m[13]);
        G(s, 3, 4, 9, 14, m[14], m[15]);
    }

    private static void G(Span<uint> s, int a, int b, int c, int d, uint mx, uint my)
    {
        s[a] = s[a] + s[b] + mx;
        s[d] = BitOperations.RotateRight(s[d] ^ s[a], 16);
        s[c] = s[c] + s[d];
        s[b] = BitOperations.RotateRight(s[b] ^ s[c], 12);
        s[a] = s[a] + s[b] + my;
        s[d] = BitOperations.RotateRight(s[d] ^ s[a], 8);
        s[c] = s[c] + s[d];
        s[b] = BitOperations.RotateRight(s[b] ^ s[c], 7);
    }
}
