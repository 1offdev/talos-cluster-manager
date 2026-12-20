# Third-party notices

The [0BSD license](LICENSE) covers original Talos Cluster Manager code. Upstream binaries, libraries and assets retain their own licenses. The container distributes five unmodified CLI executables. Flux and Argo CD are optional downloads. The repository keeps both lock files under `Manager/` and browser notices in `Manager/wwwroot/`. In a published app, look under `notices/` for the locks and `wwwroot/` for browser notices. The image uses `/app` as its application directory.

| Component | License and source |
|---|---|
| Optional IBM Granite 4.0 Nano 350M Q4_K_M | [Apache 2.0](notices/Apache-2.0.txt). [IBM GGUF release with embedded tokenizer](https://huggingface.co/ibm-granite/granite-4.0-350m-GGUF/tree/e9eb7109c8415b16669bb0a2207c151babc4d18a) |
| Optional llama.cpp v1.2.0 | [MIT](notices/llama.cpp.txt). [Stable release](https://github.com/ggml-org/llama.cpp/releases/tag/v1.2.0) and [corresponding binaries](https://github.com/ggml-org/llama.cpp/releases/tag/b13368) |
| talosctl v1.14.8 | [Mozilla Public License 2.0](notices/MPL-2.0.txt). Obtain the corresponding unmodified source from [the exact Talos release](https://github.com/siderolabs/talos/archive/refs/tags/v1.14.8.tar.gz). |
| Litestream v0.5.20 | [Apache 2.0](notices/Apache-2.0.txt). [Source](https://github.com/benbjohnson/litestream/tree/v0.5.20) |
| Optional Flux CLI v2.10.2 | [Apache 2.0](notices/Apache-2.0.txt). [Source](https://github.com/fluxcd/flux2/tree/v2.10.2) |
| Optional Argo CD CLI v3.6.6 | [Apache 2.0](notices/Apache-2.0.txt). [Source](https://github.com/argoproj/argo-cd/tree/v3.6.6) |
| Helm v4.3.3 | [Apache 2.0](notices/Apache-2.0.txt). [Source](https://github.com/helm/helm/tree/v4.3.3) |
| AWS SDK for .NET | [Apache 2.0](notices/Apache-2.0.txt). [Source](https://github.com/aws/aws-sdk-net) and the versions in `packages.lock.json` |
| govc v0.56.2 | [Apache 2.0](notices/Apache-2.0.txt). [VMware govmomi](https://github.com/vmware/govmomi/tree/v0.56.2/govc) |
| kubectl v1.37.1 | [Apache 2.0](notices/Apache-2.0.txt). [Kubernetes Authors](https://github.com/kubernetes/kubernetes/tree/v1.37.1/staging/src/k8s.io/kubectl) |
| ASP.NET Core, .NET, Entity Framework Core and Microsoft IdentityModel packages | [MIT](notices/MIT.txt). Copyright Microsoft Corporation, .NET Foundation and contributors. See the versions in `packages.lock.json` and the runtime image notices. |
| YamlDotNet 18.1.1 | [MIT](notices/YamlDotNet.txt). Copyright Antoine Aubry and contributors. [Source](https://github.com/aaubry/YamlDotNet/tree/2ed3325a9869c5b7109b7dda0cb17fe4294abbaa) |
| SQLitePCLRaw | [Apache 2.0](notices/Apache-2.0.txt). Copyright 2014–2026 SourceGear, LLC. [Source](https://github.com/ericsink/SQLitePCL.raw) |
| SQLite | [Public domain](notices/SQLite.txt) |
| Heroicons 2.2.0 | [MIT](https://github.com/tailwindlabs/heroicons/blob/v2.2.0/LICENSE) (`Heroicons.LICENSE.txt`). Copyright Tailwind Labs, Inc. |
| xterm.js 6.0.0 | [MIT](https://github.com/xtermjs/xterm.js/blob/6.0.0/LICENSE) (`xterm.LICENSE.txt`). [Source](https://github.com/xtermjs/xterm.js/tree/6.0.0). Browser renderer bundled from the npm release. |
| Inter 4.1 | [SIL Open Font License 1.1](https://github.com/rsms/inter/blob/v4.1/LICENSE.txt) (`Inter.LICENSE.txt`). Copyright the Inter Project Authors. |

## Distribution contents

- [CLI versions and corresponding sources](notices/cli-upstream.txt) include the exact source revisions for the binaries pinned in `tools.lock.json`. The [Go dependency index](notices/cli-dependencies.txt) links to source archives for the embedded modules, including MPL-covered code. The [kubectl notices](notices/cli-kubectl.txt) reference its vendored and staging source trees.
- [AWS SDK notices](notices/aws-sdk-net.txt) come from the [upstream notice file](https://github.com/aws/aws-sdk-net/blob/d7751b4e9a49c021fc030da36dd2e54a39703cf9/Notice.txt). The [.NET app host notices](notices/dotnet-host.txt) come from Microsoft.NETCore.App.Host 11.0.1. Publish also copies the distinct ASP.NET Core, .NET library and System.IO.Hashing notices from restored packages.
- Microsoft supplies the [.NET runtime image](https://github.com/dotnet/dotnet-docker). The image retains the runtime and distribution notices. The [Ubuntu source index](notices/ubuntu-sources.txt) lists the exact versions for both Linux architectures. Open the corresponding Launchpad page and download the source descriptor and all source archives in its download section. The image build checks the installed source versions against this list. `/app/notices/os-packages.tsv` lists each installed binary package, version, source package and source version. See `/etc/os-release`, `/usr/share/doc/<package>/copyright` and `/usr/share/common-licenses` for distribution details where available. The image's 0BSD label describes TCM code only.
- Operators acquire Talos VM images, charts and workload images separately. Check their terms before mirroring or redistributing them. Ask TCM downloads IBM’s unmodified GGUF and the official llama.cpp archive directly from their publishers only when an administrator enables Granite. These artifacts are excluded from the TCM repository and image. The image includes Ubuntu’s libgomp1 from the listed GCC 16 source package for CPU inference.

## Release review

Run from the repository root in Bash with the pinned SDK and Python 3. Use a clean publish directory.

```bash
out=$(mktemp -d) &&
dotnet restore Manager --locked-mode &&
dotnet publish Manager --no-restore -c Release -o "$out" &&
python3 Checks/licenses.py "$out"
```

The approved-tool workflow runs the same notice check before image publication. Review changed inputs before updating individual SHA-256 entries in `Checks/licenses.json`. Text hashes use LF endings. Never refresh the list solely to pass CI.

1. Inspect the exact upstream release, copyright, license, notices and corresponding source for each new or changed component, including transitive packages. Check commercial use, redistribution and modification terms. Apply this to model weights, tokenizer files and native runtimes independently, even if the model card lists a permissive license.
2. For llama.cpp, obtain the binary tag from the stable release’s `nightly-tag.txt`, verify both tags resolve to the same commit and verify each archive checksum and license. For each bundled CLI, verify both Linux binaries against the lock file. Compare embedded Go module lists and replacements, check module archives against embedded Go checksums and review nested license and notice files. For vendored builds such as kubectl, inspect the matching upstream source tree. Refresh the source links and notices with the tool pins. Retain required upstream contacts verbatim.
3. Review the final image SBOM and OS package list for each architecture. Keep required notices and arrange access to exact corresponding source for any GPL/LGPL or other covered packages under their applicable terms. An inventory or a link to a general project page alone does not satisfy source delivery requirements. Repeat when the runtime image or system packages change.
