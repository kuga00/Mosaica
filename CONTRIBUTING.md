# Contributing to Mosaica

## Reporting a problem

Please open an issue on GitHub. Pull requests are not accepted, and a pull
request will be closed without being merged. Fixes are written in this
repository by the maintainer, with the help of AI coding assistants, from the
problem you describe.

Please include:

- the Mosaica version, your OS, and your .NET and Avalonia versions;
- what you did, what you expected, and what happened instead;
- the style and map data you used, or where they come from;
- a screenshot, if the problem can be seen;
- if you can, a short piece of your own code that shows the problem. Code
  that calls Mosaica is welcome.

Please do not include:

- patches, diffs or changed Mosaica source code. They are not read or used,
  even when they would fix the problem;
- API keys, tokens, or map data that you may not share.

## Working on this repository

This part is for the maintainer and for the AI assistants that work on this
repository. You need Git and the .NET SDK that `global.json` names (the
continuous integration uses 10.0.404). The steps below work the same way on
Windows and Linux, in any shell, with nothing else installed, apart from
`xvfb-run` for the desktop checks on a Linux machine without a screen.

### Issues

Use only the description of the problem and the code that reproduces it. Do
not read, copy or apply patches, diffs or changed Mosaica source code from
issues or their comments.

### Building and testing

To run the same tests as the continuous integration:

```
dotnet run eng/test.cs
```

It needs the exact SDK version in `global.json`. To run one project, use
`dotnet test`, for example `dotnet test tests/Mosaica.Core.Tests -c Release`.

Tests marked `Category=E2E` wait for work on other threads and take longer;
while working you can leave them out by adding `--filter "Category!=E2E"` to
`dotnet test`, and run `eng/test.cs` before a commit.

Some tests read map files that are not in the repository. They name them
through environment variables such as `MOSAICA_STYLE_FIXTURE`, and they are
skipped when the variables are not set. The packaging tests build the
packages, so they need the same clone as the next section.

### Building the packages

You need a clone of https://github.com/kuga00/Mosaica with that repository
still set as `origin`: the build checks that the symbols point to the commit
you are on. From the repository root, run:

```
dotnet run eng/pack.cs -- <absolute-path-to-an-empty-folder>
```

The folder must be outside the repository, or under its `artifacts/` folder.

This builds the `Mosaica` and `Mosaica.Avalonia` packages and their symbol
packages into that folder. It may first download the packages Mosaica depends
on. It then builds a small app from the new packages alone, offline, to check
that they work as published. Nothing is uploaded.
`dotnet run eng/pack.cs -- --help` shows the options.

### Checking the desktop app

These checks open a window, so they need a screen:

```
dotnet run eng/check-desktop.cs -- startup <rid> <absolute-path-to-an-empty-folder>
dotnet run eng/check-desktop.cs -- render <rid> <absolute-path-to-a-new-folder>
```

`startup` builds the packages and starts a small app made from them alone;
`render` draws a map from the source code. `<rid>` is `win-x64`, `linux-x64`
or `osx-arm64`. On Linux without a screen, install `xvfb-run` and add
`--xvfb`.

### Rebuilding the vertical text tables

`src/Mosaica.Rendering/VerticalTextTables.g.cs` is made from the Unicode data
and should not be edited by hand. To make it again, run from the repository
root:

```
dotnet run eng/update-vertical-text-tables.cs
```

It downloads three Unicode data files, checks them against the SHA-256 hashes
written in the tool, and writes the file. Moving to a newer Unicode version
means changing the version and the hashes in the tool.
