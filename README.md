# Castle.Facilities.NHibernateIntegration

**This fork is maintained exclusively for FSTV.** We do not maintain the original project for the wider community, provide external support or accept external issues, feature requests or pull requests.

This facility integrates NHibernate sessions with Castle Windsor and [Castle.Transactions](https://github.com/Liwoj/Castle.Transactions). It derives from [mahara’s fork](https://github.com/mahara/Castle.Facilities.NHibernateIntegration) of the [original Castle project](https://github.com/castleproject-deprecated/Castle.Facilities.NHibernateIntegration-READONLY).

## Build and test

Use Windows, PowerShell 7.4+, Git, the .NET Framework 4.8 runtime, the .NET 10 SDK and the .NET 11 SDK (CI uses 11.0.101). Install SQL Server Express LocalDB with `SqlLocalDB.exe` on PATH. Keep the temporary directory on NTFS.

```powershell
pwsh ./build.ps1
```

The script restores into an isolated cache, builds Release, runs the standard tests on **net48** and **net10.0**, then packs both targets. [src/Directory.Build.props](src/Directory.Build.props) defines the targets for both libraries and tests. Explicit tests (including distributed transactions) are outside this run. Both Windows command wrappers invoke the same script.

The script creates a temporary LocalDB instance with databases `test` and `test2`. It redirects the test configuration in a temporary source copy and removes the instance afterwards. Direct test runs use the checked-in connection strings and can change database schemas. Use only disposable databases.

On .NET 10, the default disk cache of `PersistentConfigurationBuilder` requires the removed `BinaryFormatter` and throws `PlatformNotSupportedException`. Use the default (non-persistent) builder or supply a compatible `IConfigurationPersister`. The legacy disk round trips are tested on .NET Framework 4.8.

## Transactions dependency

[Directory.Packages.props](Directory.Packages.props) pins both packages to the same exact `TransactionsVersion` and records the SHA-256 digest of the release's `SHA256SUMS` file in `TransactionsManifestSha256`. Update both values together after verifying a new [Castle.Transactions release](https://github.com/Liwoj/Castle.Transactions/releases).

The build checks the downloaded manifest against that digest, verifies both packages and compares their source commit with the release tag via `git ls-remote`. This works without a GitHub API token. It also checks the restore source and resolved contents. There is no public feed fallback for this pair.

To test both repositories together before a release, run these commands from their common parent with a fresh output directory. Match the version to the pin. The explicit `-TransactionsPath` option checks the local packages against their own manifest and skips the published manifest digest and remote tag checks.

```powershell
pwsh ./Castle.Transactions/build.ps1 -Version 5.4.3 -OutputDirectory ./tx-candidate
pwsh ./Castle.Facilities.NHibernateIntegration/build.ps1 -TransactionsPath ./tx-candidate
```

For IDE restore, put the verified pair of `.nupkg` files in `artifacts/transactions/` in this repository. CI always downloads the pinned release. Publish Transactions first, then update the pin when adopting a new pair.

## Packages and releases

Local output goes into a fresh directory under `artifacts/packages/` by default. Local builds use `5.0.0-local` unless given `-Version`. They record HEAD as the base commit and may include local edits. When rebuilding a source archive without Git metadata, supply the original full commit ID via `-Revision` and the original version via `-Version`.

Each repository has its own version sequence. To release, push a new `vX.Y.Z` tag on the approved commit. [GitHub Actions](.github/workflows/build.yml) builds and tests that commit, verifies package metadata and publishes the tested `.nupkg` and `.snupkg` files with `SHA256SUMS` on [GitHub Releases](https://github.com/Liwoj/Castle.Facilities.NHibernateIntegration/releases). Branch, pull request and manual builds only produce artifacts.

Never move a released tag or replace a published asset. Use a new version for corrections. We do not publish to NuGet.org. FSTV imports approved packages into its local feed separately.

## License

Copyright © 2004–2024 Castle Project. Distributed under the [Apache License 2.0](LICENSE).
