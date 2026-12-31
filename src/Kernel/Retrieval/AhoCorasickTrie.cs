using System.Collections.Frozen;

namespace CognitiveRp.Kernel.Retrieval;

/// <summary>
/// Self-contained Aho-Corasick multi-pattern entity matcher using <see cref="FrozenDictionary{TKey, TValue}"/>
/// for fast O(n) entity detection in Retrieval Stage 1.
/// </summary>
public sealed class AhoCorasickTrie
{
    private sealed class Node
    {
        public Dictionary<char, int> Children { get; } = [];
        public int Fail { get; set; }
        public List<string> Outputs { get; } = [];
    }

    private readonly FrozenDictionary<char, int>[] _transitions;
    private readonly int[] _fail;
    private readonly string[][] _outputs;

    public static readonly AhoCorasickTrie Empty = new([]);

    public AhoCorasickTrie(IEnumerable<string> patterns)
    {
        var nodes = new List<Node> { new() };

        foreach (string raw in patterns)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string pat = raw.Trim();
            int cur = 0;
            foreach (char rawCh in pat)
            {
                char ch = char.ToLowerInvariant(rawCh);
                if (!nodes[cur].Children.TryGetValue(ch, out int next))
                {
                    next = nodes.Count;
                    nodes.Add(new Node());
                    nodes[cur].Children[ch] = next;
                }
                cur = next;
            }
            if (!nodes[cur].Outputs.Contains(pat, StringComparer.Ordinal))
            {
                nodes[cur].Outputs.Add(pat);
            }
        }

        // BFS failure links
        var queue = new Queue<int>();
        foreach (var (_, child) in nodes[0].Children)
        {
            nodes[child].Fail = 0;
            queue.Enqueue(child);
        }

        while (queue.Count > 0)
        {
            int state = queue.Dequeue();
            foreach (var (ch, next) in nodes[state].Children)
            {
                int fail = nodes[state].Fail;
                while (fail != 0 && !nodes[fail].Children.ContainsKey(ch))
                {
                    fail = nodes[fail].Fail;
                }
                int targetFail = nodes[fail].Children.TryGetValue(ch, out int fNext) ? fNext : 0;
                nodes[next].Fail = targetFail;
                if (nodes[targetFail].Outputs.Count > 0)
                {
                    nodes[next].Outputs.AddRange(nodes[targetFail].Outputs);
                }
                queue.Enqueue(next);
            }
        }

        _transitions = new FrozenDictionary<char, int>[nodes.Count];
        _fail = new int[nodes.Count];
        _outputs = new string[nodes.Count][];
        for (int i = 0; i < nodes.Count; i++)
        {
            _transitions[i] = nodes[i].Children.ToFrozenDictionary();
            _fail[i] = nodes[i].Fail;
            _outputs[i] = nodes[i].Outputs.Count == 0 ? [] : [.. nodes[i].Outputs];
        }
    }

    public List<string> FindMatches(ReadOnlySpan<char> text)
    {
        var matches = new List<string>();
        if (_transitions.Length <= 1 || text.IsEmpty)
        {
            return matches;
        }

        int state = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char ch = char.ToLowerInvariant(text[i]);
            while (state != 0 && !_transitions[state].ContainsKey(ch))
            {
                state = _fail[state];
            }

            if (_transitions[state].TryGetValue(ch, out int next))
            {
                state = next;
            }

            string[] outs = _outputs[state];
            if (outs.Length > 0)
            {
                for (int k = 0; k < outs.Length; k++)
                {
                    if (!matches.Contains(outs[k], StringComparer.Ordinal))
                    {
                        matches.Add(outs[k]);
                    }
                }
            }
        }

        return matches;
    }
}
