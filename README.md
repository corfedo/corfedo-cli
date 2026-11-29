<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/images/corfedo-logo-dark.svg">
    <img src="docs/images/corfedo-logo-light.svg" alt="Corfedo" width="280">
  </picture>
</p>

<h1 align="center">Corfedo CLI</h1>

<p align="center">
  <a href="https://github.com/corfedo/corfedo-cli/actions/workflows/ci.yml"><img src="https://github.com/corfedo/corfedo-cli/actions/workflows/ci.yml/badge.svg" alt="CI"></a>
  <a href="https://github.com/corfedo/corfedo-cli/releases/latest"><img src="https://img.shields.io/github/v/release/corfedo/corfedo-cli?label=release" alt="Latest release"></a>
  <img src="https://img.shields.io/badge/platform-macOS%20arm64%20%7C%20Linux%20x64-555.svg" alt="macOS arm64 and Linux x64">
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-Apache--2.0-blue.svg" alt="License: Apache-2.0"></a>
  <a href="https://docs.corfedo.ai/connect/cli/"><img src="https://img.shields.io/badge/docs-docs.corfedo.ai-783B56.svg" alt="Documentation"></a>
</p>

<p align="center"><strong>Search and read code across every repository your Corfedo workspace indexes, and ask Corfedo AI, from your terminal and scripts.</strong></p>

[Corfedo](https://corfedo.ai) is a self-hosted code search and AI service. It indexes the repositories you choose
across your code hosts and answers searches and questions across them, for people and coding agents.
`corfedo` is its command-line client: one native executable that needs no .NET runtime. It signs a person in through
the browser or a script in with an API key, and gives text output for people and JSON for scripts and agents.

## Install

On macOS (Apple silicon) or Linux (x64, glibc at least as new as Ubuntu 24.04):

```sh
curl -fsSL https://raw.githubusercontent.com/corfedo/corfedo-cli/main/install.sh | sh
```

The install script downloads the latest release, verifies its checksum and links `corfedo` into `~/.local/bin`
without sudo. `CORFEDO_VERSION=vX.Y.Z` installs a given release, and `corfedo update` updates an installed copy.

Each release archive carries a signed build provenance attestation. To check a downloaded archive:

```sh
gh attestation verify corfedo-osx-arm64.tar.gz -R corfedo/corfedo-cli
```

## Usage

Sign in to your workspace once, then search, read and ask:

```sh
corfedo auth login --api https://corfedo.example.com/
corfedo search --query 'where are retries configured for HttpClient'
corfedo search --query '"SearchCode" OR /Parse\w+Query/ lang:csharp'
corfedo read github.com/acme/payments src/Payments/Program.cs --lines 1:40
corfedo symbols SearchAsync --match contains --kind method --repo 'github.com/acme/*'
corfedo ask "How does shard selection work?"
```

Bare words find the most relevant files, text in double quotes matches exactly, `/…/` is a regular expression, and
filters such as `repo:`, `file:` and `lang:` narrow the search.

Scripts and CI sign in with an API key file, a regular file readable only by its user (mode `0600` or `0400`), and
read JSON:

```sh
corfedo auth configure-api-key --key-file /run/secrets/corfedo.key.json --profile ci
corfedo search --profile ci --query 'sym:Search' --format json
corfedo search --profile ci --query 'sym:Search' --all --format jsonl --max-pages 20
```

Exit codes name the outcome: 0 for a complete result, 7 for a partial one, and other codes for the kind of failure.
`corfedo --help` and `corfedo COMMAND --help` list every option.

## Documentation

- [Install the CLI](https://docs.corfedo.ai/connect/cli/)
- [Sign in and profiles](https://docs.corfedo.ai/connect/cli/sign-in-and-profiles/)
- [Search and read](https://docs.corfedo.ai/connect/cli/search-and-read/), [ask Corfedo AI](https://docs.corfedo.ai/connect/cli/ask/)
  and [conversations](https://docs.corfedo.ai/connect/cli/conversations/)
- [Scripting](https://docs.corfedo.ai/connect/cli/scripting/): JSON output, request files, paging limits and exit codes
- [CLI commands](https://docs.corfedo.ai/reference/cli/) and the [search syntax](https://docs.corfedo.ai/reference/search-syntax/)

## Related repositories

- [corfedo-dotnet-sdk](https://github.com/corfedo/corfedo-dotnet-sdk): the .NET client the CLI is built on
- [corfedo-python-sdk](https://github.com/corfedo/corfedo-python-sdk): Python client with LangChain and Pydantic AI integrations
- [corfedo-typescript-sdk](https://github.com/corfedo/corfedo-typescript-sdk): TypeScript client with Vercel AI SDK and LangChain.js integrations
- [corfedo-install](https://github.com/corfedo/corfedo-install): installer for self-hosted Corfedo on Docker or Kubernetes

## Development

```sh
dotnet restore Corfedo.Cli.slnx --locked-mode
dotnet test Corfedo.Cli.slnx --no-restore -c Release
dotnet publish src/Corfedo.Cli -c Release -r osx-arm64 -o artifacts/native -p:PublishAot=true -p:NuGetLockFilePath=obj/aot-packages.lock.json
./artifacts/native/corfedo version
```

See [CONTRIBUTING.md](CONTRIBUTING.md). The CLI version is in `Version.props`, and a `vVERSION` tag publishes a
release with the native archives.

## License

Apache-2.0, see [LICENSE](LICENSE) and [NOTICE](NOTICE). The bundled API contract has its own notice in
`contracts/NOTICE` of each release archive. Corfedo names, logos and brand assets are reserved and not covered by
these licenses.
