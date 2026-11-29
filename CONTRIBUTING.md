# Contributing

The .NET SDK version is pinned in `global.json`.

```sh
dotnet restore Corfedo.Cli.slnx --locked-mode
dotnet test Corfedo.Cli.slnx --no-restore -c Release
dotnet publish src/Corfedo.Cli -c Release -r osx-arm64 -o artifacts/native -p:PublishAot=true -p:NuGetLockFilePath=obj/aot-packages.lock.json
dotnet publish tests/Corfedo.Cli.NativeSmoke -c Release -r osx-arm64 -o artifacts/native-smoke -p:PublishAot=true -p:NuGetLockFilePath=obj/aot-packages.lock.json
./artifacts/native-smoke/Corfedo.Cli.NativeSmoke
./artifacts/native-smoke/Corfedo.Cli.NativeSmoke --output-streams "$PWD/artifacts/native/corfedo"
sh build/package-native.sh osx-arm64 artifacts/native artifacts/distribution
sh tests/install-test.sh osx-arm64 "$PWD/artifacts/distribution" "$PWD/artifacts/native-smoke/Corfedo.Cli.NativeSmoke"
```

Use `linux-x64` on Linux; native builds there need `clang` and `zlib1g-dev`. The native qualification binary also
checks the credential store with `--native-store DIR`; on Linux, `CORFEDO_NATIVE_STORE=file` or `secretService` names
the store sign-in is expected to choose. Builds treat warnings as errors.

The CLI uses the public [Corfedo.Client](https://www.nuget.org/packages/Corfedo.Client) package from nuget.org and owns
no API contract of its own: `schema` and `version` read the contract bundled in that package. Package versions are
central in `Directory.Packages.props`, and every project commits its `packages.lock.json`. After changing a package
reference or version, run `dotnet restore` without `--locked-mode` and commit the updated lock files. CI restores in
locked mode and fails on stale lock files.

The CLI version is `<Version>` in `Version.props`. Releases are built from `v<Version>` tags.

Commit messages follow [Conventional Commits](https://www.conventionalcommits.org/en/v1.0.0/) as described in the
[organization contributing guide](https://github.com/corfedo/.github/blob/main/CONTRIBUTING.md#commit-messages).

Pull requests and security reports follow the same guide. Contributions are licensed under Apache-2.0, the license of
this repository. No contributor license agreement is required.

## Continuous integration and releases

`workflows/ci.yml` validates the CLI on pushes to main and pull requests, on Linux x64 and macOS arm64. It restores
locked dependencies, tests command behavior, builds the native CLI and runs the command, profile and output-stream
qualification, the credential store and cross-process lock qualification (Keychain on macOS, the file store on Linux),
packages the archive and tests installation and failed upgrades with it.

`workflows/release.yml` runs for a `vVERSION` tag, or manually for an existing tag started from that tag. Its build
jobs check that the tag matches `Version.props`, test, build and package the native CLI for each target once and test
installation from the archive. The publish job runs in the `release` environment, whose required reviewers approve
each release. It checks that the tag still points to the run's commit, verifies the archives' revision and checksums,
attests their build provenance and creates the GitHub release with notes from the Conventional Commits since the
previous tag.

Release assets are `corfedo-linux-x64.tar.gz` and `corfedo-osx-arm64.tar.gz`, each with `<archive>.sha256`. An archive
holds the native executable, `README.md`, `LICENSE`, `NOTICE` and the API contract's notices; debug symbols are
excluded. `install.sh` downloads these files from the GitHub release. Linux builds run on Ubuntu 24.04, so they need
its glibc or newer.
