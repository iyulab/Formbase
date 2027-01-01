# Licenses of the published images

The server images `ghcr.io/iyulab/formbase` from `0.8.0` to `0.44.0` were published without a list of what they contain besides Formbase. This folder is that
list. Images after `0.44.0` carry their own in `/licenses`.

Formbase itself is under the [Apache License 2.0](../../LICENSE).

| | |
|---|---|
| [THIRD-PARTY.md](THIRD-PARTY.md) | The NuGet packages in `0.44.0`, each with its license and copyright |
| [BASE-IMAGE.md](BASE-IMAGE.md) | The Ubuntu packages in `0.44.0`, each with the address of its exact source |
| [named/](named) | The texts of the licenses that are named in the lists |
| [texts/](texts) | The licenses and notices the NuGet packages bring themselves |

The list is the same for `linux/amd64` and `linux/arm64`.

## Earlier versions

They hold other versions of the packages and some other packages, under the same licenses: MIT, Apache-2.0 and PostgreSQL. The base is
Ubuntu 24.04 up to `0.39.1` and Ubuntu 26.04 after it. An image answers for itself what is in it; with `0.8.0` as the example:

```bash
# The NuGet packages, under "libraries". The license of each is on https://www.nuget.org/packages/<name>/<version>
docker run --rm --entrypoint cat ghcr.io/iyulab/formbase:0.8.0 /app/Formbase.Host.deps.json

# The Ubuntu packages, each with the name and version of its source package
docker run --rm --entrypoint dpkg-query ghcr.io/iyulab/formbase:0.8.0 -W -f='${Package} ${Version}  ${source:Package} ${source:Version}\n'

# The copyright notices of the Ubuntu packages, the texts of the licenses they name, and the notices of .NET
docker create --name notices ghcr.io/iyulab/formbase:0.8.0
docker cp -L notices:/usr/share/doc ./doc
docker cp -L notices:/usr/share/common-licenses ./common-licenses
docker cp notices:/usr/share/dotnet/LICENSE.txt ./dotnet-LICENSE.txt
docker cp notices:/usr/share/dotnet/ThirdPartyNotices.txt ./dotnet-ThirdPartyNotices.txt
docker rm notices
```

## Source code of the Ubuntu packages

The packages are Ubuntu's own builds, unmodified. Parts of them are under the GNU GPL or LGPL. The exact source of each is at
`https://launchpad.net/ubuntu/+source/<source package>/<source version>`, and the second command above gives both names. A version that
begins with a number and a colon (`1:3.12-1`) is written with them.
