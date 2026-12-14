# Third-party notices

The [0BSD license](LICENSE) covers original Talos Cluster Manager code. Upstream binaries, libraries and assets retain their own licenses. The container distributes unmodified CLI executables. Their versions and checksums are pinned in the [tool manifest](Manager/tools.lock.json).

| Component | License and source |
|---|---|
| talosctl v1.14.8 | [Mozilla Public License 2.0](notices/MPL-2.0.txt). Obtain the corresponding unmodified source from [the exact Talos release](https://github.com/siderolabs/talos/archive/refs/tags/v1.14.8.tar.gz). |
| govc v0.56.2 | [Apache 2.0](notices/Apache-2.0.txt). [VMware govmomi](https://github.com/vmware/govmomi/tree/v0.56.2/govc) |
| kubectl v1.37.1 | [Apache 2.0](notices/Apache-2.0.txt). [Kubernetes Authors](https://github.com/kubernetes/kubernetes/tree/v1.37.1/staging/src/k8s.io/kubectl) |
| ASP.NET Core, .NET, Entity Framework Core and Microsoft IdentityModel packages | [MIT](notices/MIT.txt). Copyright Microsoft Corporation, .NET Foundation and contributors. See [package versions](Manager/packages.lock.json) and the runtime image notices. |
| SQLitePCLRaw | [Apache 2.0](notices/Apache-2.0.txt). Copyright 2014–2025 SourceGear, LLC. [Source](https://github.com/ericsink/SQLitePCL.raw) |
| SQLite | [Public domain](notices/SQLite.txt) |
| Heroicons | [MIT](Manager/wwwroot/Heroicons.LICENSE.txt). Copyright Tailwind Labs, Inc. |
| Inter | [SIL Open Font License 1.1](Manager/wwwroot/Inter.LICENSE.txt). Copyright the Inter Project Authors. |

The image includes the license texts under `/app/notices` and the asset notices under `/app/wwwroot`. Microsoft supplies the [.NET runtime image](https://github.com/dotnet/dotnet-docker). Refer to its included distribution and third-party notices for base system components. Talos VM images are obtained separately from Image Factory during provisioning.
