---
name: mudblazor-docs
description: 'Look up version-accurate MudBlazor parameters, events, methods, enums, and examples with the muddocs CLI before writing or changing .razor or .razor.cs files that use Mud* components, when a Mud* member or enum value is uncertain, or when a build error names a MudBlazor member.'
license: GPL-2.0-only
compatibility: Requires the .NET 10 SDK and the MudDocs .NET tool (dotnet tool install -g MudDocs). Network access is needed only for the one-time muddocs index per MudBlazor version.
---
# MudBlazor Docs Cheat Sheet
## Rules
1. Query narrow metadata (props, events, methods with --filter) before fetching full examples.
2. Rely on default compact output format unless requested otherwise.
3. Use --help only if an edge-case flag is needed.
4. Always pass the consumer project's exact MudBlazor version: read `Version` from `<PackageReference Include="MudBlazor" ...>` in the .csproj or Directory.Packages.props. Never assume a version.
5. Never invent Mud* member names; verify them first.
6. Exit code 3: run the hinted muddocs index command once. Exit code 4: use the suggested names or muddocs search. Exit code 2: fix arguments using the hint.

## Setup & Global Options
- Install: dotnet tool install -g MudDocs (upgrade: dotnet tool update -g MudDocs)
- Index once per version (first run can take minutes): muddocs index --version <ver>
- Required: --version <ver> (X.Y.Z or X.Y.Z-prerelease) on every query and on index, or set MUDBLAZOR_VERSION
- Optional: --data-path <dir> | --format compact|markdown|json

## Command Templates
- muddocs search <query...> --version <ver> [--in name|description|parameters|examples|all] [--limit N]
- muddocs list --version <ver> [--category <cat>] [--desc]
- muddocs categories --version <ver>
- muddocs component <name> --version <ver> [--no-inherited] [--no-examples]
- muddocs props <name> --version <ver> [--filter <names>] [--category <cat>] [--required-only] [--no-inherited] [--limit N] [--desc]
- muddocs events <name> --version <ver> [--filter <names>] [--no-inherited] [--limit N] [--desc]
- muddocs methods <name> --version <ver> [--filter <names>] [--no-inherited] [--limit N] [--desc]
- muddocs examples <name> --version <ver> [--names-only] [--filter <text>] [--limit N]
- muddocs example <name> <example-name...> --version <ver>
- muddocs related <name> --version <ver> [--type all|parent|child|sibling|commonly_used_with]
- muddocs api <type> --version <ver> [--members all|properties|methods|events] [--desc]
- muddocs enum <name> --version <ver> [--desc]
- muddocs index --version <ver> | muddocs index-status [--version <ver>]

<names> is comma-separated exact names or globs; quote patterns containing * or ?. <text> is a case-insensitive substring.