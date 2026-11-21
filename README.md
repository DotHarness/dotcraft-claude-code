<div align="center">

![DotCraft Claude Code](https://github.com/DotHarness/resources/raw/master/dotcraft-claude-code/banner.png)

[DotCraft](https://github.com/DotHarness/dotcraft) · [License](./LICENSE) · [Spec](./specs/claude-code-backend.md)

Use your Claude subscription in DotCraft.

</div>

## Install

1. Install Claude Code.
2. Install **Claude Code** from DotCraft's plugin marketplace and enable it.
3. In provider settings, add a **Claude Code** provider, sign in, and select a model.

## Build

Requires the .NET 10 SDK, Node.js 20 or later, and PowerShell 7.

```powershell
.\build.bat
```

## Test

```powershell
dotnet test dotcraft-claude-code.sln
npm --prefix desktop test
```
