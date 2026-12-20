using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Claims;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;

namespace Manager;

// Only installation uses HTTPS. Inference is a short-lived CPU process with no server or prompt cache.
internal sealed partial class Granite(string root, Sessions sessions, IDbContextFactory<Store> stores, CancellationToken stopping)
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly string directory = Path.GetFullPath(Path.Combine(root, "assistant"));
    private int configuring;
    private string? executable;
    private DateTime modelStamp;
    private string ModelPath => Path.Combine(directory, Model.FileName);
    private string EnabledPath => Path.Combine(directory, "enabled");
    internal bool Enabled
    {
        get
        {
            if (Binary == null || !File.Exists(EnabledPath)) return false;
            try { return File.ReadAllText(EnabledPath) == Build; }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }
    }
    internal bool NeedsUpdate => Available && Status == null && File.Exists(EnabledPath) && !Enabled;
    internal bool Available => Binary != null;
    internal string? Status { get; private set; }
    internal string? Error { get; private set; }
    internal event Action? Changed;

    internal async Task Configure(ClaimsPrincipal user, bool enable)
    {
        if (!sessions.Valid(user) || Binary == null || Interlocked.Exchange(ref configuring, 1) != 0) return;
        try
        {
            Status = enable ? "Preparing local AI…" : "Stopping local AI…";
            Changed?.Invoke();
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            limit.CancelAfter(TimeSpan.FromMinutes(5));
            await gate.WaitAsync(limit.Token);
            try
            {
                if (!sessions.Valid(user)) return;
                await using (var db = await stores.CreateDbContextAsync(limit.Token))
                    await Audit.Write(db, "admin", "Assistant", enable ? "Requested local Granite setup" : "Requested local Granite shutdown");
                Error = null;
                if (File.Exists(EnabledPath)) File.Delete(EnabledPath);
                executable = null;
                if (!enable) return;
                Directory.CreateDirectory(directory);
                foreach (var item in new[] { Binary, Model })
                {
                    var path = Path.Combine(directory, item.FileName);
                    Status = $"Verifying {item.Label}…";
                    Changed?.Invoke();
                    if (File.Exists(path))
                    {
                        try { await ArtifactDownloads.Verify(item, path, limit.Token); continue; }
                        catch (SafeError) { File.Delete(path); }
                    }
                    Status = $"Downloading {item.Label}…";
                    Changed?.Invoke();
                    var temp = path + ".partial";
                    File.Delete(temp);
                    try
                    {
                        await ArtifactDownloads.Official(item, temp, limit.Token);
                        File.Move(temp, path);
                    }
                    finally { File.Delete(temp); }
                }
                Status = "Testing CPU inference…";
                Changed?.Invoke();
                await Prepare(limit.Token);
                using var probe = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
                probe.CancelAfter(TimeSpan.FromSeconds(20));
                if (await Generate("Reply with OK.", probe.Token, "root ::= \"OK\"") != "OK")
                    throw new SafeError("Granite did not pass its local inference check.");
                if (sessions.Valid(user)) await File.WriteAllTextAsync(EnabledPath, Build, limit.Token);
            }
            finally { gate.Release(); }
        }
        catch (SafeError e) { Error = e.Message; }
        catch (OperationCanceledException) { Error = "Setup timed out. Check download access and available CPU."; }
        catch (HttpRequestException) { Error = "Download failed. Check HTTPS access to GitHub and Hugging Face including their download hosts."; }
        catch (Exception) { Error = "Setup failed. Check disk space, execute permissions and the CPU runtime requirements."; }
        finally { Status = null; Interlocked.Exchange(ref configuring, 0); Changed?.Invoke(); }
    }

    private async Task Prepare(CancellationToken ct)
    {
        if (executable != null && File.GetLastWriteTimeUtc(ModelPath) == modelStamp) return;
        executable = null;
        var archive = Path.Combine(directory, Binary!.FileName);
        await ArtifactDownloads.Verify(Binary, archive, ct);
        await ArtifactDownloads.Verify(Model, ModelPath, ct);
        modelStamp = File.GetLastWriteTimeUtc(ModelPath);
        // Rebuild from the verified archive after every restart. Never reuse an unpacked executable.
        var unpacked = Path.Combine(directory, "runtime");
        if (Directory.Exists(unpacked)) Directory.Delete(unpacked, true);
        Directory.CreateDirectory(unpacked);
        await using var gzip = new GZipStream(File.OpenRead(archive), CompressionMode.Decompress);
        await TarFile.ExtractToDirectoryAsync(gzip, unpacked, false, ct);
        executable = Path.Combine(unpacked, "llama-" + Build, "llama-completion");
    }

    private async Task<string> Generate(string prompt, CancellationToken ct, string? grammar = null)
    {
        var start = new ProcessStartInfo(executable!)
        {
            WorkingDirectory = Path.GetDirectoryName(executable)!,
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.Environment.Clear();
        start.Environment["HOME"] = directory;
        foreach (var arg in new[] { "--offline", "-m", ModelPath, "-ngl", "0", "-t", "4", "-tb", "4", "-c", "2048",
            "-n", "96", "--temp", "0", "--no-warmup", "--no-display-prompt", "--no-escape", "--color", "off",
            "-cnv", "-st", "-f", "/dev/stdin" })
            start.ArgumentList.Add(arg);
        if (grammar != null)
        {
            start.ArgumentList.Add("--grammar");
            start.ArgumentList.Add(grammar);
        }
        using var process = Process.Start(start)!;
        using var cancel = ct.Register(() =>
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        });
        var output = process.StandardOutput.ReadToEndAsync(ct);
        var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, ct);
        await process.StandardInput.WriteLineAsync(prompt.AsMemory(), ct);
        process.StandardInput.Close();
        await Task.WhenAll(process.WaitForExitAsync(ct), output, errors);
        if (process.ExitCode != 0) throw new SafeError("CPU inference failed. On Linux check libgomp1 and execute permissions on the data volume.");
        return (await output).Replace("[end of text]", "").Trim();
    }

    internal async Task<HelpReply> Answer(string question, HelpTopic? previous, HelpReply guide, CancellationToken cancel)
    {
        if (!Enabled || Status != null) return guide;
        if (!gate.Wait(0)) return guide with { LocalStatus = "Local AI busy · Showing the guide" };
        try
        {
            if (!Enabled) return guide;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel, stopping);
            limit.CancelAfter(TimeSpan.FromSeconds(15));
            var ct = limit.Token;
            await Prepare(ct);
            var query = Regex.Replace(question, @"[<>\p{C}]", " ");
            var followUp = previous != null && Regex.IsMatch(query, @"(?i)\b(it|that|them|those|this|also|instead|again|they)\b");
            var context = followUp ? $"Previous topic: {previous!.Title} {previous.Answer}\n" : "";
            var topic = guide.Topic;
            if (topic == null)
            {
                // Use a generated paraphrase as a second search, never as operational advice.
                var expansion = await Generate($"""
                    Rewrite the last question as one standalone Kubernetes or Talos support question.
                    Keep the meaning. Do not answer. Use the previous topic only for follow-up questions.
                    {context}Question: {query}
                    """, ct);
                var match = HelpEngine.Shared.Ask(expansion, previous: previous?.Id).Topic;
                if (followUp && previous != null && (match == null || match.Id == previous.Id))
                {
                    var related = HelpEngine.Shared.Ask(previous.Title).Related;
                    return guide with
                    {
                        Note = "Are you asking about the previous topic or a related task?",
                        Related = [previous, .. related],
                        LocalStatus = "Granite · Follow-up"
                    };
                }
                if (match == null) return guide;
                if (!SharesTerms(match, question))
                {
                    // A paraphrase can bridge vocabulary gaps, but never silently switch the subject.
                    return guide with
                    {
                        Note = "Did you mean one of these topics?",
                        Related = guide.Related.Prepend(match).DistinctBy(t => t.Id).Take(3).ToArray(),
                        LocalStatus = "Granite · Suggested topics"
                    };
                }
                topic = match;
                guide = new(topic, guide.Related, "This guide entry may help.");
            }

            var sentences = Facts(topic);
            if (sentences.Length < 2) return guide;
            var prompt = $"""
                Answer the last question by quoting one or two relevant sentences from the guide.
                Use exact wording. If the guide does not answer the question, reply UNKNOWN.
                Guide: {topic.Title} {topic.Answer}
                {context}Question: {query}
                """;
            // Only static guide content goes in the grammar. The question travels exclusively through stdin.
            var candidates = Candidates(query, sentences);
            if (candidates.Length == 0) return guide;
            var choices = string.Join(" | ", candidates.Select(s => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\""));
            var grammar = "root ::= \"UNKNOWN\" | fact (\" \" fact)?\nfact ::= " + choices;
            var draft = await Generate(prompt, ct, grammar);
            var highlight = Extract(draft, candidates);
            return guide with { Highlights = highlight, LocalStatus = highlight == null
                ? "Granite · Showing the full guide" : "Granite · From the TCM guide" };
        }
        catch (Exception) when (!cancel.IsCancellationRequested)
        {
            Error = "Local inference failed. Check the runtime and re-enable Granite to verify the files.";
            return guide with { LocalStatus = "Local AI unavailable · Showing the guide" };
        }
        finally { gate.Release(); }
    }

    private static bool SharesTerms(HelpTopic topic, string question)
    {
        var keywords = Regex.Matches($"{topic.Keywords} {topic.Title}", "[a-zA-Z0-9]{3,}")
            .Select(m => m.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        keywords.ExceptWith(["the", "how", "for", "what", "can", "does", "with", "and", "why", "where", "are"]);
        return Regex.Matches(question, "[a-zA-Z0-9]{3,}").Any(m => keywords.Contains(m.Value));
    }

    internal static string[] Facts(HelpTopic topic) =>
        Regex.Split(topic.Answer, @"(?<=[.!?])\s+(?=[A-Z])").Where(s => s.Length >= 14).ToArray();

    internal static string[] Candidates(string query, string[] sentences)
    {
        // Do not emphasize a tangential sentence over one with a stronger match to the question.
        var terms = HelpEngine.Words(query).ToHashSet();
        int Overlap(string sentence) => HelpEngine.Words(sentence).Intersect(terms).Count();
        var best = Math.Max(1, sentences.Select(Overlap).DefaultIfEmpty().Max());
        return sentences.Where(s => Overlap(s) >= best).ToArray();
    }

    internal static string[]? Extract(string draft, string[] candidates)
    {
        var selected = candidates.Where(s => draft.Contains(s, StringComparison.Ordinal)).Take(2).ToArray();
        return selected.Length == 0 ? null : selected;
    }
}
