using System.Text.RegularExpressions;

namespace Manager;

internal enum TerminalTarget { Client, Cluster, Controls, Center }

internal sealed record TerminalCommand(string Tool, string[] Args, TerminalTarget Target, string Label)
{
    internal static readonly string[] Examples = [
        "kubectl config current-context", "kubectl get crds",
        "kubectl -n flux-system get kustomizations.kustomize.toolkit.fluxcd.io",
        "kubectl -n flux-system get gitrepositories.source.toolkit.fluxcd.io",
        "kubectl -n argocd get applications.argoproj.io",
        "kubectl get nodes -o wide", "kubectl get pods -A", "kubectl get services -A",
        "kubectl get deployments -A", "kubectl get namespaces", "kubectl get pods -n kube-system -w",
        "kubectl top nodes", "kubectl top pods -A", "kubectl api-resources", "kubectl version",
        "talosctl services", "talosctl etcd status", "talosctl etcd members", "talosctl version",
        "talosctl get members", "talosctl get links", "talosctl get addresses", "talosctl get disks",
        "talosctl get extensions", "talosctl get machinestatus", "talosctl containers",
        "flux get all -A", "flux get kustomizations -A", "flux get sources git -A", "flux get helmreleases -A",
        "flux version --client", "argocd app list", "argocd proj list", "argocd version --client --short",
        "helm list -A", "helm list", "govc about", "govc ls /", "govc find / -type m",
        "govc find / -type h", "govc find / -type p", "govc find / -type s",
        "govc datacenter.info", "govc datastore.info", "govc host.info", "govc pool.info",
        "govc find / -type d", "govc find / -type f", "govc find / -type g",
        "govc find / -type n", "govc find / -type c",
        "kubectl version --client", "talosctl version --client", "helm version", "govc version", "litestream version",
        "kubectl --help", "talosctl --help", "helm --help", "govc help", "litestream help"
    ];

    private static readonly string[] Resources = [
        "pods", "po", "services", "svc", "deployments", "deploy", "replicasets", "daemonsets", "statefulsets",
        "nodes", "no", "namespaces", "ns", "persistentvolumes", "pv", "persistentvolumeclaims", "pvc",
        "storageclasses", "jobs", "cronjobs", "ingresses", "endpoints", "replicationcontrollers",
        "crds", "gitrepositories.source.toolkit.fluxcd.io", "kustomizations.kustomize.toolkit.fluxcd.io",
        "applications.argoproj.io", "deployments,statefulsets,pods"
    ];

    private static bool Name(string value) => value.Length is > 0 and <= 253 &&
        Regex.IsMatch(value, @"^[a-z0-9][a-z0-9.-]*\z", RegexOptions.CultureInvariant);

    // Accept only table output and known read operations. No arbitrary flags, plugins,
    // local paths, templates, credentials or endpoint overrides reach a managed tool.
    internal static TerminalCommand? Parse(string line)
    {
        if (line.Length > 512 || line.Any(char.IsControl)) return null;
        var words = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length < 2) return null;
        var tool = words[0];
        var args = words[1..];
        var label = $"{tool} {args[0]}";
        var text = string.Join(' ', words);
        if (Examples.Contains(text))
        {
            var target = words switch
            {
                ["flux" or "argocd", ..] => TerminalTarget.Cluster,
                [_, "--help" or "help"] or [_, "version", "--client"] => TerminalTarget.Client,
                ["helm" or "govc" or "litestream", "version"] => TerminalTarget.Client,
                ["govc", ..] => TerminalTarget.Center,
                ["talosctl", "etcd", ..] => TerminalTarget.Controls,
                _ => TerminalTarget.Cluster
            };
            return new(tool, args, target, text);
        }

        if (words is ["govc", "ls" or "vm.info" or "host.info" or "pool.info" or "datastore.info", var path] &&
            path.StartsWith('/') && path.Split('/').Skip(1).All(part => part is not ("" or "." or "..") &&
                part.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')))
            return new(tool, args, TerminalTarget.Center, label);

        // Normalize kubectl's leading namespace flag into the same validated argument path.
        if (words is ["kubectl", "-n" or "--namespace", var ns, "get" or "top", ..] && Name(ns))
        {
            args = [words[3], words[1], ns, .. words[4..]];
            label = $"kubectl {args[0]}";
        }
        var get = label == "kubectl get";
        var top = label == "kubectl top";
        if (!get && !top && label != "helm list") return null;
        bool scope = false, wide = false, watch = false;
        var positional = new List<string>();
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "-A" or "--all-namespaces" when !scope: scope = true; break;
                case "-n" or "--namespace" when !scope && i + 1 < args.Length && Name(args[i + 1]):
                    i++;
                    scope = true;
                    break;
                case "-o" or "--output" when get && !wide && i + 1 < args.Length && args[i + 1] == "wide":
                    i++;
                    wide = true;
                    break;
                case "-w" or "--watch" when get && !watch: watch = true; break;
                default:
                    if (!Name(args[i]) && !(get && positional.Count == 0 && args[i] == "deployments,statefulsets,pods")) return null;
                    positional.Add(args[i]);
                    break;
            }
        }
        if (get || top)
        {
            if (positional.Count is < 1 or > 2 || !Resources.Contains(positional[0]) ||
                positional.Count == 2 && positional[0].Contains(',') ||
                top && positional[0] is not ("nodes" or "pods")) return null;
            label += " " + positional[0];
        }
        else if (positional.Count != 0) return null;
        return new(tool, args, TerminalTarget.Cluster, label);
    }
}
