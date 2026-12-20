using System.Text.RegularExpressions;

namespace Manager;

internal record HelpTopic(string Id, string Title, string Answer, string Source, string Keywords, string[] Examples);
internal record HelpReply(HelpTopic? Topic, HelpTopic[] Related, string? Note = null, string[]? Highlights = null, string? LocalStatus = null, bool Uncertain = false, long[]? Questions = null)
{
    internal static readonly HelpReply OutsideGuide = new(null, [],
        "I couldn’t connect that to the TCM guide. I can explain a setting, walk you through a cluster task or help troubleshoot an integration. If this is about TCM, name the feature or use Explain item.");
}

// Immutable after training. Only the reviewed examples train the intent classifier.
internal sealed class HelpEngine
{
    private readonly HelpTopic[] topics;
    private readonly Dictionary<string, double[]> weights = [];
    private readonly Dictionary<string, double>[] index;
    private readonly HashSet<string>[] subjects;
    private readonly HashSet<string> subjectVocabulary;
    private static readonly HashSet<string> ProductTerms = [
        "vcenter", "vmware", "vsphere", "talos", "talosctl", "kubernetes", "kubectl", "govc", "etcd", "drs",
        "kubeconfig", "talosconfig", "vip", "dhcp", "gitops", "sso", "passkey", "cordon", "taint", "worker",
        "autoscaling", "ovf", "ova", "litestream", "s3", "helm", "cilium", "flannel", "flux", "argo"
    ];
    private readonly Dictionary<string, double> rarity;
    private readonly ILookup<int, string> vocabulary;
    private static readonly HashSet<string> Stop = new(("a an the how do i my is are on at what where which when why " +
        "to in of for with from it that this can you we me would could should please tcm and or does there need want tell " +
        "about some get have be if will use using used like just more our your by as see find mean happens another make stuff app here explain thing things").Split(' '));

    internal static readonly HelpEngine Shared = new(References.All);

    internal static IEnumerable<string> Words(string text)
    {
        foreach (Match m in Regex.Matches(text.ToLowerInvariant(), "[a-z0-9]+"))
        {
            var word = m.Value;
            if (word.Length is < 2 or > 32 || Stop.Contains(word)) continue;
            yield return word switch
            {
                "greyed" or "grayed" => "disabled",
                "k8s" or "kube" => "kubernetes",
                "vips" => "vip",
                "vm" or "vms" => "vm",
                "backups" or "backing" => "backup",
                "passwords" => "password",
                "sso" or "oidc" or "oauth" => "sso",
                "adding" or "expand" or "increase" => "add",
                "removing" or "delete" or "destroy" => "remove",
                "upgrading" or "upgrades" => "upgrade",
                "scaling" => "scale",
                "deploying" or "creating" => "create",
                "workers" => "worker",
                "bigip" => "f5",
                "vcpus" or "vcpu" => "cpu",
                "ips" => "ip",
                "addresses" => "address",
                "machines" => "machine",
                "drains" or "draining" or "drained" => "drain",
                "cordoning" or "cordoned" => "cordon",
                "domains" => "domain",
                "leases" => "lease",
                "disks" => "disk",
                "alerts" => "alert",
                "secrets" => "secret",
                "downloads" or "downloading" => "download",
                "files" => "file",
                "datastores" => "datastore",
                "hosts" => "host",
                "pods" => "pod",
                "automatically" => "automatic",
                "permissions" => "permission",
                "reinstalling" => "reinstall",
                "members" => "member",
                "groups" => "group",
                "applications" => "application",
                "proxies" => "proxy",
                "nodes" => "node",
                "clusters" => "cluster",
                "folders" => "folder",
                "pools" => "pool",
                "passkeys" => "passkey",
                "users" => "user",
                "runners" => "runner",
                _ => word
            };
        }
    }

    private static IEnumerable<string> Features(string[] words) =>
        words.Concat(words.Zip(words.Skip(1), (a, b) => $"{a} {b}")).Distinct();

    internal HelpEngine(HelpTopic[] topics)
    {
        this.topics = topics;
        // Answer prose and navigation paths help rank matches, but cannot establish a subject.
        subjects = topics.Select(t => Words(t.Title + " " + t.Keywords).ToHashSet()).ToArray();
        subjectVocabulary = subjects.SelectMany(words => words).ToHashSet();
        index = topics.Select(t =>
        {
            var counts = new Dictionary<string, double>();
            void Include(string text, double weight)
            {
                foreach (var feature in Features(Words(text).ToArray()))
                    counts[feature] = counts.GetValueOrDefault(feature) + weight;
            }
            Include(t.Title, t.Examples.Length == 0 ? 7 : 4);
            Include(t.Keywords, 3);
            Include(t.Source, .7);
            Include(t.Answer, .6);
            foreach (var example in t.Examples) Include(example, 1);
            return counts;
        }).ToArray();
        rarity = index.SelectMany(d => d.Keys).GroupBy(w => w)
            .ToDictionary(g => g.Key, g => Math.Log((topics.Length + 1.0) / (g.Count() + .5)));
        vocabulary = rarity.Keys.Where(w => !w.Contains(' ')).ToLookup(w => w.Length);

        // Sparse single-layer network with one softmax output per topic.
        var samples = topics.SelectMany((t, i) => t.Examples.Append(t.Title).Select(text =>
            (Target: i, Inputs: Features(Words(text).ToArray()).Select(key =>
            {
                if (!weights.TryGetValue(key, out var row)) weights[key] = row = new double[topics.Length];
                return row;
            }).ToArray()))).ToArray();
        var logits = new double[topics.Length];
        var random = new Random(97);
        for (int epoch = 0; epoch < 16; epoch++)
        {
            random.Shuffle(samples);
            foreach (var sample in samples)
            {
                Array.Clear(logits);
                foreach (var row in sample.Inputs)
                    for (int i = 0; i < logits.Length; i++) logits[i] += row[i];
                double total = 0;
                for (int i = 0; i < logits.Length; i++) total += logits[i] = Math.Exp(logits[i]);
                var rate = .65 / Math.Max(1, sample.Inputs.Length);
                foreach (var row in sample.Inputs)
                    for (int i = 0; i < logits.Length; i++)
                        row[i] += rate * ((i == sample.Target ? 1 : 0) - logits[i] / total);
            }
        }
    }

    // Correct one insertion, deletion, substitution or transposition when unambiguous.
    private string Correct(string word)
    {
        if (word.Length < 5 || rarity.ContainsKey(word)) return word;
        string? match = null;
        for (int n = word.Length - 1; n <= word.Length + 1; n++)
            foreach (var candidate in vocabulary[n])
            {
                int i = 0;
                while (i < Math.Min(n, word.Length) && candidate[i] == word[i]) i++;
                bool close = n != word.Length
                    ? candidate.AsSpan(i + (n > word.Length ? 1 : 0)).SequenceEqual(word.AsSpan(i + (n < word.Length ? 1 : 0)))
                    : candidate.AsSpan(i + 1).SequenceEqual(word.AsSpan(i + 1)) ||
                      i + 1 < n && candidate[i] == word[i + 1] && candidate[i + 1] == word[i] &&
                      candidate.AsSpan(i + 2).SequenceEqual(word.AsSpan(i + 2));
                if (!close) continue;
                if (match != null) return word;
                match = candidate;
            }
        return match ?? word;
    }

    public HelpReply Ask(string query, string? page = null, string? previous = null)
    {
        if (query.Length > 320) return new(null, [], "Keep your question under 320 characters.");
        var words = Words(query).Take(32).Select(Correct).ToArray();
        var keys = Features(words).Where(rarity.ContainsKey).ToArray();
        var terms = words.Distinct().ToArray();
        if (keys.Length == 0) return HelpReply.OutsideGuide;
        var scores = new double[topics.Length];
        foreach (var key in keys)
        {
            weights.TryGetValue(key, out var row);
            for (int i = 0; i < topics.Length; i++)
            {
                var frequency = index[i].GetValueOrDefault(key);
                scores[i] += rarity[key] * frequency / (frequency + 2) + (row?[i] ?? 0) * .85;
            }
        }
        // Prefer workflow guidance unless a specific field or integration is a stronger match.
        for (int i = 0; i < topics.Length; i++)
        {
            var reference = topics[i];
            if (reference.Examples.Length != 0 || scores[i] == 0) continue;
            var exact = query.Contains(reference.Title, StringComparison.OrdinalIgnoreCase);
            scores[i] *= exact && reference.Title.Length >= 5 ? 1.2 : .65;
        }

        var context = Regex.IsMatch(query, @"\b(it|that|those|them|also|instead|again)\b", RegexOptions.IgnoreCase);
        // A lone shared word in a longer request is weak evidence, even when rare.
        // Count distinct terms per candidate, not matching pairs across the whole index.
        var known = terms.Count(subjectVocabulary.Contains);
        bool Relevant(int i)
        {
            var matches = terms.Count(term => index[i].GetValueOrDefault(term) >= 1);
            if (matches == 0) return false;
            if (matches == 1)
                return terms.Length == 1 || terms.Any(term => subjects[i].Contains(term) &&
                    term is not ("create" or "write" or "show" or "start" or "new" or "add" or "change" or "number" or "run") &&
                    (ProductTerms.Contains(term) || known * 2 > terms.Length || terms.Length == 2));
            return matches * 3 > terms.Length || terms.Any(subjects[i].Contains);
        }
        var ranked = Enumerable.Range(0, topics.Length).Where(i => scores[i] > .5)
            .OrderByDescending(i => scores[i] + (topics[i].Id == page ? .7 : 0) +
                (context && topics[i].Id == previous ? 1.1 : 0)).ToArray();
        var supported = ranked.Where(Relevant).ToArray();
        if (supported.Length == 0) return HelpReply.OutsideGuide;
        var best = supported[0];
        if (scores[best] < 1.45)
            return new(null, supported.Take(3).Select(i => topics[i]).ToArray(),
                "I couldn’t match that confidently. Try a feature name or a shorter question.", Uncertain: true);
        if (supported.Length > 1 && scores[supported[1]] >= scores[best] * .90 && topics[best].Id != page &&
            !topics[best].Examples.Append(topics[best].Title).Contains(query, StringComparer.OrdinalIgnoreCase))
            return new(null, supported.Take(3).Select(i => topics[i]).ToArray(), "Which of these did you mean?", Uncertain: true);
        return new(topics[best], ranked.Where(i => i != best && scores[i] > scores[best] * .32)
            .Take(2).Select(i => topics[i]).ToArray());
    }
}
