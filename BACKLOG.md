# Backlog

Parked ideas, newest first. Each dated.

## Publish to NuGet with Trusted Publishing, not an API key (2026-12-05)

nuget.org caps new API keys at 30 days, so `publish.ps1` meets an expired key on almost every
release (1.4.0 and 1.5.0 both did). Trusted Publishing lets a GitHub Actions workflow push with
no key at all: a workflow triggered by the release tag, packing and pushing the same nupkg that
goes on the GitHub release. The same applies to xrm-events-2-code and xrm-document-x-ray, which
share the key.

## Find the lowest XrmToolBox the tool runs on (2026-12-05)

The XrmToolBoxPackage reference sets the oldest XrmToolBox that can load the tool; it is
1.2025.7.71 only because that was current when the project started. Lower is better for users,
but only as far as the tool has been seen to work:

1. Find the lowest package version it compiles against (the hard floor is somewhere around
   XrmToolBox's move to .NET Framework 4.8 and changes in McTools.Xrm.Connection).
2. Download that XrmToolBox and run the tool in it with `tests\xtb.ps1 -XrmToolBoxPath`: Load,
   tick, Write, the About box from XrmToolBox's menu, settings remembered across a reopen.
3. Set the csproj reference and the nuspec `XrmToolBox` dependency to it, together.

Small benefit (XrmToolBox prompts to update), so not worth doing inside a release.
