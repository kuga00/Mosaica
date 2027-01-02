# Behavior tests

These tests look at a map control from the outside, as a user does. They run the same steps against every UI
version: real pointer input on a virtual X display, and a check of the pixels that the map shows. They use only
public API, so they stay valid when the inside of a control changes.

- `Mosaica.Behavior` is the test program. It knows no UI framework. It starts Xvfb, serves a synthetic map on
  127.0.0.1 (and can hold tiles back), moves the pointer with `xdotool`, and reads the place, zoom and tile level
  from the screen. `Rows.cs` holds the behaviors, one test each.
- `Mosaica.Behavior.AvaloniaHost` and `Mosaica.Behavior.WpfHost` show a public `MapControl` in a window. They carry
  out commands from standard input and report clicks and load states. They decide nothing.
- `Host` is the command loop that the hosts share. A new UI version needs only another `IMapWindow`.

## Run

Linux with `Xvfb` and `xdotool` is required. WPF runs on LibreWPF, which needs the WPF library built first.
Run this from the repository root:

```bash
dotnet build -c Release src/Mosaica.UI.Wpf
dotnet build -c Release tests/Behavior/Mosaica.Behavior.WpfHost
dotnet build -c Release tests/Behavior/Mosaica.Behavior.AvaloniaHost
dotnet build -c Release tests/Behavior/Mosaica.Behavior
dotnet tests/Behavior/Mosaica.Behavior/bin/Release/net10.0/Mosaica.Behavior.dll
```

Options: `--host avalonia|wpf`, `--row A1,B5`, `--repeat 3`, `--jobs 1` to `3` (rows at the same time, 2 by
default), `--images <folder>` (screen images of failed rows, `tests/Behavior/artifacts` by default).

The result is a table of behaviors and hosts: `○` behaves as described, `×` does not, `!` the test itself could not
run, `-` not covered. Touch input and screens with different scales are not covered. Failures listed in
`Rows.KnownFailures` do not fail the run, as long as they fail at the listed step. Each has a short reason, which is
printed with the result. A listed row that starts to work fails the run, so that the list stays correct, unless it is
marked as `Varies`: then the result differs from run to run, and neither result counts as a failure.

Rows about the moment right after a change copy the screen without a pause (`Watch`), so that a short flash is seen.
The result shows the longest time between two copies; above 50 ms the run is a `!`.
