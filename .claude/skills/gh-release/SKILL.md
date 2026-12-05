---
name: gh-release
description: Project specifics for releasing Plugin Step Codegen; read alongside the global gh-release skill.
---

# gh-release: Plugin Step Codegen

Only what differs from the global skill.

## Leave XrmToolBoxPackage alone

Run the package bump with `-Exclude XrmToolBoxPackage`.

It is a compile-time reference to the host (`PrivateAssets` all): XrmToolBox supplies its own
assemblies at run time, so the version referenced ships nothing and fixes nothing. What it does
set is the oldest XrmToolBox the tool can load in, which the nuspec's `XrmToolBox` dependency
declares. Keep the two equal, and keep them as low as the tool has been seen to run on.

Raise it only when the tool needs something a newer XrmToolBox has, and say so in the changelog.
Lowering it is an experiment of its own: compile against the older package, then run the tool in
that XrmToolBox through `tests\xtb.ps1 -XrmToolBoxPath`. Compiling alone proves nothing about
settings, the About hook or the work queue.

Learned on 1.5.0 (2026-12-05): the routine bump took it from 1.2025.7.71 to 1.2025.10.74, needed
an explicit McTools.Xrm.Connection reference (the package is built against a newer one than its
nuspec asks for) and would have cut off XrmToolBox 1.2025.7-1.2025.9, for nothing the tool used.
It was reverted before publishing.

## The rest

Version in both the csproj `<Version>` and the nuspec `<version>`; store notes generated from
CHANGELOG.md by `release-notes.ps1 -Write`, checked by `publish.ps1`; publish to NuGet before
tagging. The details are in the release-process memory.
