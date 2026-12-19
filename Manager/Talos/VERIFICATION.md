# Talos release pins

The [v1.14.8 release](https://github.com/siderolabs/talos/releases/tag/v1.14.8) and `talosctl gen config --help` both specify Kubernetes 1.37.1. The manager targets VMware amd64 guests on vSphere. On Linux and macOS, [the managed installer](../../OPERATIONS.md#managed-cli-versions) installs the three private CLI binaries. It checks the [release asset digest](https://api.github.com/repos/siderolabs/talos/releases/tags/v1.14.8) and [official kubectl checksum](https://dl.k8s.io/release/v1.37.1/bin/linux/arm64/kubectl.sha256) pinned at review time.

The [VMware guide](https://docs.siderolabs.com/talos/v1.14/platform-specific-installations/virtualized-platforms/vmware) supplies the schematic, Layer2VIPConfig and EthernetConfig patches. VMware sets `net.ifnames=0` in [Talos v1.14.8](https://github.com/siderolabs/talos/blob/v1.14.8/internal/app/machined/pkg/runtime/v1alpha1/platform/vmware/vmware.go). The downloaded OVA uses VmxNet3 and virtual hardware version 15. The [system extension](https://github.com/siderolabs/talos-vmtoolsd#installation-as-a-talos-system-extension) runs inside Talos before cluster bootstrap. Do not install a second daemon or provision credentials for a DaemonSet.

To audit the public [Image Factory API](https://github.com/siderolabs/image-factory/blob/main/docs/api.md) pins in an empty temporary directory, run the following commands.

```sh
curl -fsS https://factory.talos.dev/version/v1.14.8/extensions/official |
  python3 -c 'import json,sys; print([x for x in json.load(sys.stdin) if x["name"] == "siderolabs/vmtoolsd-guest-agent"])'
curl -fsS https://factory.talos.dev/schematics -H "Content-Type: application/json" \
  -d '{"customization":{"systemExtensions":{"officialExtensions":["siderolabs/vmtoolsd-guest-agent"]}}}'
id=903b2da78f99adef03cbbd4df6714563823f63218508800751560d3bc3557e40
curl -fSL "https://factory.talos.dev/image/$id/v1.14.8/vmware-amd64.ova" -o talos.ova
echo 'b24fa30f5d08ac41ef60baf96b0db584d4922540b340e00f785bf1a90bcf5614  talos.ova' | sha256sum -c -
tar xOf talos.ova disk.mf
tar xOf talos.ova disk.ovf | sha256sum
tar xOf talos.ova disk.vmdk | sha256sum
```

Both files matched the included manifest and a second download matched the pinned OVA digest. The Factory confirmed extension v1.5.1. The OVA pin relies on initial HTTPS retrieval and local verification. The Factory's separate checksum endpoint requires Enterprise access. If Factory rebuilds an asset and its bytes change, review its provenance and manifest before updating the pin.

An isolated test using the actual application process runner generated cluster secrets, validated both machine configurations in cloud mode, and reproduced identical machine files on regeneration. It confirmed the VIP was only in the control-plane patch and both files disabled generic TX checksumming on flannel.1. Synthetic Kubernetes node JSON passed for five healthy nodes and failed with a non-ready node or duplicate address. Live deployment, bootstrap and cluster health checks require operator-supplied infrastructure.

## Alternate deployment versions

[Release metadata](https://github.com/siderolabs/talos/releases/tag/v1.14.7) identifies v1.14.7 as stable. Its [Kubernetes constants](https://github.com/siderolabs/talos/blob/v1.14.7/pkg/machinery/constants/constants.go) default to 1.37.1. The adjacent [1.37.0 release](https://github.com/kubernetes/kubernetes/releases/tag/v1.37.0) is also selectable. The default remains v1.14.8 with 1.37.1.

The same schematic produced a v1.14.7 OVA of 252856320 bytes with SHA-256 `21c2f0bfeb07335d9f19dff4f75f9a9464629366d54837f964d918a46da94cfb`. Both embedded files matched disk.mf. The Factory registry returned amd64 VMware installer manifests for both Talos versions. The CLI defaults the installer to its own release even with an alternate version flag. Generation therefore sets the VMware installer schematic and version explicitly. Local talosctl tests generated and validated both roles for all four combinations.

The [v1.14.6 release](https://github.com/siderolabs/talos/releases/tag/v1.14.6) is also stable and defaults to Kubernetes 1.37.1. The same schematic returned a VMware OVA of 252682240 bytes with SHA-256 `7259ba55ecaa2452c52e718f943545804c0ade583c068db9ee6d34e08ea65de7`. Both embedded files matched disk.mf. The VMware installer index included a Linux amd64 manifest. The local CLI generation and validation test covers each of the six supported version combinations.

### Rebuilt v1.14.7 image

On 19 December 2026 two verified HTTPS downloads from the same schematic returned SHA-256 `2636769056f52fad241ad94e1486686df6bd92b547262e8256d0a300eb980f03`, still 252856320 bytes. The new disk.ovf and disk.vmdk matched disk.mf. The OVF differed only in the embedded disk size. Comparing the decompressed VMDK blocks against the earlier pinned archive found six changed 64 KiB blocks out of 3853 allocated blocks. The new GRUB configuration identifies Talos v1.14.7 and retains VMware guestinfo and net.ifnames=0. Both exact archive digests are accepted for this release. Neither the bundled manifest nor file size alone authorizes a new build.

To check a specific release from the repository root with the .NET SDK, use an empty temporary cache through Checks. This exercises the manager HTTP handler, redirect restrictions, size and SHA-256 verification, and a second read with networking disabled in the test adapter.

```sh
dotnet run --project Checks -c Release -- --download-ova v1.14.6
```
