# The base image

This image is built on mcr.microsoft.com/dotnet/aspnet:11.0, unmodified.

.NET is under the MIT license: /usr/share/dotnet/LICENSE.txt and /usr/share/dotnet/ThirdPartyNotices.txt.
The Ubuntu packages keep their notices in /usr/share/doc/<package>/copyright. Where the last column says so, the notice names the GNU GPL or LGPL, for all of the package or for a part of it. The links lead to the exact source packages.

| Package | Version | Source | GPL or LGPL |
|---|---|---|---|
| apt | 3.2.2ubuntu0.1 | https://launchpad.net/ubuntu/+source/apt/3.2.2ubuntu0.1 | yes |
| base-files | 14ubuntu6.3 | https://launchpad.net/ubuntu/+source/base-files/14ubuntu6.3 | yes |
| base-passwd | 3.6.8 | https://launchpad.net/ubuntu/+source/base-passwd/3.6.8 | yes |
| bash | 5.3-2ubuntu1 | https://launchpad.net/ubuntu/+source/bash/5.3-2ubuntu1 | yes |
| bsdutils | 1:2.41.3-3ubuntu2.4 | https://launchpad.net/ubuntu/+source/util-linux/2.41.3-3ubuntu2.4 | yes |
| ca-certificates | 20261130ubuntu0.26.04.1 | https://launchpad.net/ubuntu/+source/ca-certificates/20261130ubuntu0.26.04.1 | yes |
| coreutils | 9.5-1ubuntu2+0.0.0~ubuntu25 | https://launchpad.net/ubuntu/+source/coreutils-from/0.0.0~ubuntu25 | yes |
| coreutils-from-uutils | 0.0.0~ubuntu25 | https://launchpad.net/ubuntu/+source/coreutils-from/0.0.0~ubuntu25 | yes |
| dash | 0.5.12-12ubuntu3 | https://launchpad.net/ubuntu/+source/dash/0.5.12-12ubuntu3 | yes |
| debconf | 1.5.92 | https://launchpad.net/ubuntu/+source/debconf/1.5.92 |  |
| debianutils | 5.23.2build1 | https://launchpad.net/ubuntu/+source/debianutils/5.23.2build1 | yes |
| diffutils | 1:3.12-1ubuntu0.1 | https://launchpad.net/ubuntu/+source/diffutils/1:3.12-1ubuntu0.1 | yes |
| dpkg | 1.23.7ubuntu1.1 | https://launchpad.net/ubuntu/+source/dpkg/1.23.7ubuntu1.1 | yes |
| e2fsprogs | 1.47.2-3ubuntu4 | https://launchpad.net/ubuntu/+source/e2fsprogs/1.47.2-3ubuntu4 | yes |
| findutils | 4.10.0-3build2 | https://launchpad.net/ubuntu/+source/findutils/4.10.0-3build2 | yes |
| gcc-16-base | 16-20260322-1ubuntu1.1 | https://launchpad.net/ubuntu/+source/gcc-16/16-20260322-1ubuntu1.1 | yes |
| gnu-coreutils | 9.7-3ubuntu2.1 | https://launchpad.net/ubuntu/+source/coreutils/9.7-3ubuntu2.1 | yes |
| gpgv | 2.4.8-4ubuntu3.2 | https://launchpad.net/ubuntu/+source/gnupg2/2.4.8-4ubuntu3.2 | yes |
| grep | 3.12-1 | https://launchpad.net/ubuntu/+source/grep/3.12-1 | yes |
| gzip | 1.14-1~exp2ubuntu1.1 | https://launchpad.net/ubuntu/+source/gzip/1.14-1~exp2ubuntu1.1 | yes |
| hostname | 3.25build1 | https://launchpad.net/ubuntu/+source/hostname/3.25build1 | yes |
| init-system-helpers | 1.69 | https://launchpad.net/ubuntu/+source/init-system-helpers/1.69 | yes |
| libacl1 | 2.3.2-2 | https://launchpad.net/ubuntu/+source/acl/2.3.2-2 | yes |
| libapt-pkg7.0 | 3.2.2ubuntu0.1 | https://launchpad.net/ubuntu/+source/apt/3.2.2ubuntu0.1 | yes |
| libattr1 | 1:2.5.2-4ubuntu0.1 | https://launchpad.net/ubuntu/+source/attr/1:2.5.2-4ubuntu0.1 | yes |
| libaudit-common | 1:4.1.2-1ubuntu0.1 | https://launchpad.net/ubuntu/+source/audit/1:4.1.2-1ubuntu0.1 | yes |
| libaudit1 | 1:4.1.2-1ubuntu0.1 | https://launchpad.net/ubuntu/+source/audit/1:4.1.2-1ubuntu0.1 | yes |
| libblkid1 | 2.41.3-3ubuntu2.4 | https://launchpad.net/ubuntu/+source/util-linux/2.41.3-3ubuntu2.4 | yes |
| libbsd0 | 0.12.2-2build2 | https://launchpad.net/ubuntu/+source/libbsd/0.12.2-2build2 |  |
| libbz2-1.0 | 1.0.8-6ubuntu0.1 | https://launchpad.net/ubuntu/+source/bzip2/1.0.8-6ubuntu0.1 | yes |
| libc-bin | 2.43-2ubuntu2.8 | https://launchpad.net/ubuntu/+source/glibc/2.43-2ubuntu2.8 | yes |
| libc-gconv-modules-extra | 2.43-2ubuntu2.8 | https://launchpad.net/ubuntu/+source/glibc/2.43-2ubuntu2.8 | yes |
| libc6 | 2.43-2ubuntu2.8 | https://launchpad.net/ubuntu/+source/glibc/2.43-2ubuntu2.8 | yes |
| libcap-ng0 | 0.8.5-4build5 | https://launchpad.net/ubuntu/+source/libcap-ng/0.8.5-4build5 | yes |
| libcom-err2 | 1.47.2-3ubuntu4 | https://launchpad.net/ubuntu/+source/e2fsprogs/1.47.2-3ubuntu4 | yes |
| libcrypt1 | 1:4.5.1-1 | https://launchpad.net/ubuntu/+source/libxcrypt/1:4.5.1-1 | yes |
| libdb5.3t64 | 5.3.28+dfsg2-10ubuntu1 | https://launchpad.net/ubuntu/+source/db5.3/5.3.28+dfsg2-10ubuntu1 | yes |
| libdebconfclient0 | 0.280ubuntu1 | https://launchpad.net/ubuntu/+source/cdebconf/0.280ubuntu1 | yes |
| libext2fs2t64 | 1.47.2-3ubuntu4 | https://launchpad.net/ubuntu/+source/e2fsprogs/1.47.2-3ubuntu4 | yes |
| libgcc-s1 | 16-20260322-1ubuntu1.1 | https://launchpad.net/ubuntu/+source/gcc-16/16-20260322-1ubuntu1.1 | yes |
| libgcrypt20 | 1.12.0-2ubuntu1.1 | https://launchpad.net/ubuntu/+source/libgcrypt20/1.12.0-2ubuntu1.1 | yes |
| libgmp10 | 2:6.3.0+dfsg-5ubuntu2 | https://launchpad.net/ubuntu/+source/gmp/2:6.3.0+dfsg-5ubuntu2 | yes |
| libgpg-error0 | 1.58-2 | https://launchpad.net/ubuntu/+source/libgpg-error/1.58-2 | yes |
| libicu78 | 78.2-2ubuntu1.1 | https://launchpad.net/ubuntu/+source/icu/78.2-2ubuntu1.1 | yes |
| liblz4-1 | 1.10.0-8 | https://launchpad.net/ubuntu/+source/lz4/1.10.0-8 | yes |
| liblzma5 | 5.8.3-1ubuntu0.1 | https://launchpad.net/ubuntu/+source/xz-utils/5.8.3-1ubuntu0.1 | yes |
| libmd0 | 1.1.0-2build4 | https://launchpad.net/ubuntu/+source/libmd/1.1.0-2build4 |  |
| libmount1 | 2.41.3-3ubuntu2.4 | https://launchpad.net/ubuntu/+source/util-linux/2.41.3-3ubuntu2.4 | yes |
| libncursesw6 | 6.6+20251231-1 | https://launchpad.net/ubuntu/+source/ncurses/6.6+20251231-1 |  |
| libpam-modules | 1.7.0-5ubuntu3.2 | https://launchpad.net/ubuntu/+source/pam/1.7.0-5ubuntu3.2 | yes |
| libpam-modules-bin | 1.7.0-5ubuntu3.2 | https://launchpad.net/ubuntu/+source/pam/1.7.0-5ubuntu3.2 | yes |
| libpam-runtime | 1.7.0-5ubuntu3.2 | https://launchpad.net/ubuntu/+source/pam/1.7.0-5ubuntu3.2 | yes |
| libpam0g | 1.7.0-5ubuntu3.2 | https://launchpad.net/ubuntu/+source/pam/1.7.0-5ubuntu3.2 | yes |
| libpcre2-8-0 | 10.46-1ubuntu0.1 | https://launchpad.net/ubuntu/+source/pcre2/10.46-1ubuntu0.1 |  |
| libproc2-0 | 2:4.0.4-9ubuntu1 | https://launchpad.net/ubuntu/+source/procps/2:4.0.4-9ubuntu1 | yes |
| libseccomp2 | 2.6.0-2ubuntu5 | https://launchpad.net/ubuntu/+source/libseccomp/2.6.0-2ubuntu5 | yes |
| libselinux1 | 3.9-4build1 | https://launchpad.net/ubuntu/+source/libselinux/3.9-4build1 | yes |
| libsemanage-common | 3.9-1build1 | https://launchpad.net/ubuntu/+source/libsemanage/3.9-1build1 | yes |
| libsemanage2 | 3.9-1build1 | https://launchpad.net/ubuntu/+source/libsemanage/3.9-1build1 | yes |
| libsepol2 | 3.9-2 | https://launchpad.net/ubuntu/+source/libsepol/3.9-2 | yes |
| libsmartcols1 | 2.41.3-3ubuntu2.4 | https://launchpad.net/ubuntu/+source/util-linux/2.41.3-3ubuntu2.4 | yes |
| libss2 | 1.47.2-3ubuntu4 | https://launchpad.net/ubuntu/+source/e2fsprogs/1.47.2-3ubuntu4 | yes |
| libssl3t64 | 3.5.5-1ubuntu3.8 | https://launchpad.net/ubuntu/+source/openssl/3.5.5-1ubuntu3.8 | yes |
| libstdc++6 | 16-20260322-1ubuntu1.1 | https://launchpad.net/ubuntu/+source/gcc-16/16-20260322-1ubuntu1.1 | yes |
| libsystemd0 | 259.9-0ubuntu0.1 | https://launchpad.net/ubuntu/+source/systemd/259.9-0ubuntu0.1 | yes |
| libtinfo6 | 6.6+20251231-1 | https://launchpad.net/ubuntu/+source/ncurses/6.6+20251231-1 |  |
| libudev1 | 259.9-0ubuntu0.1 | https://launchpad.net/ubuntu/+source/systemd/259.9-0ubuntu0.1 | yes |
| libuuid1 | 2.41.3-3ubuntu2.4 | https://launchpad.net/ubuntu/+source/util-linux/2.41.3-3ubuntu2.4 | yes |
| libxxhash0 | 0.8.3-2build1 | https://launchpad.net/ubuntu/+source/xxhash/0.8.3-2build1 | yes |
| libzstd1 | 1.5.7+dfsg-3ubuntu0.1 | https://launchpad.net/ubuntu/+source/libzstd/1.5.7+dfsg-3ubuntu0.1 | yes |
| login | 1:4.16.0-2+really2.41.3-3ubuntu2.4 | https://launchpad.net/ubuntu/+source/util-linux/2.41.3-3ubuntu2.4 | yes |
| login.defs | 1:4.17.4-2ubuntu3.2 | https://launchpad.net/ubuntu/+source/shadow/1:4.17.4-2ubuntu3.2 | yes |
| logsave | 1.47.2-3ubuntu4 | https://launchpad.net/ubuntu/+source/e2fsprogs/1.47.2-3ubuntu4 | yes |
| mawk | 1.3.4.20260129-1 | https://launchpad.net/ubuntu/+source/mawk/1.3.4.20260129-1 | yes |
| mount | 2.41.3-3ubuntu2.4 | https://launchpad.net/ubuntu/+source/util-linux/2.41.3-3ubuntu2.4 | yes |
| ncurses-base | 6.6+20251231-1 | https://launchpad.net/ubuntu/+source/ncurses/6.6+20251231-1 |  |
| ncurses-bin | 6.6+20251231-1 | https://launchpad.net/ubuntu/+source/ncurses/6.6+20251231-1 |  |
| openssl | 3.5.5-1ubuntu3.8 | https://launchpad.net/ubuntu/+source/openssl/3.5.5-1ubuntu3.8 | yes |
| openssl-provider-legacy | 3.5.5-1ubuntu3.8 | https://launchpad.net/ubuntu/+source/openssl/3.5.5-1ubuntu3.8 | yes |
| passwd | 1:4.17.4-2ubuntu3.2 | https://launchpad.net/ubuntu/+source/shadow/1:4.17.4-2ubuntu3.2 | yes |
| perl-base | 5.40.1-7ubuntu0.7 | https://launchpad.net/ubuntu/+source/perl/5.40.1-7ubuntu0.7 | yes |
| procps | 2:4.0.4-9ubuntu1 | https://launchpad.net/ubuntu/+source/procps/2:4.0.4-9ubuntu1 | yes |
| rust-coreutils | 0.10.0-1ubuntu2~26.04.2 | https://launchpad.net/ubuntu/+source/rust-coreutils/0.10.0-1ubuntu2~26.04.2 |  |
| sed | 4.9-2ubuntu1 | https://launchpad.net/ubuntu/+source/sed/4.9-2ubuntu1 | yes |
| sensible-utils | 0.0.26build1 | https://launchpad.net/ubuntu/+source/sensible-utils/0.0.26build1 | yes |
| sysvinit-utils | 3.15-5ubuntu1 | https://launchpad.net/ubuntu/+source/sysvinit/3.15-5ubuntu1 | yes |
| tar | 1.35+dfsg-4ubuntu0.5 | https://launchpad.net/ubuntu/+source/tar/1.35+dfsg-4ubuntu0.5 | yes |
| tzdata | 2026f-0ubuntu0.26.04.1 | https://launchpad.net/ubuntu/+source/tzdata/2026f-0ubuntu0.26.04.1 |  |
| tzdata-legacy | 2026f-0ubuntu0.26.04.1 | https://launchpad.net/ubuntu/+source/tzdata/2026f-0ubuntu0.26.04.1 |  |
| ubuntu-keyring | 2023.11.28.1build1 | https://launchpad.net/ubuntu/+source/ubuntu-keyring/2023.11.28.1build1 | yes |
| util-linux | 2.41.3-3ubuntu2.4 | https://launchpad.net/ubuntu/+source/util-linux/2.41.3-3ubuntu2.4 | yes |
| zlib1g | 1:1.3.dfsg+really1.3.1-1ubuntu3.2 | https://launchpad.net/ubuntu/+source/zlib/1:1.3.dfsg+really1.3.1-1ubuntu3.2 |  |

The texts of these licenses are in named/base-image/.
