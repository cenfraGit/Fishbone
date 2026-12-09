# Changelog

## 0.1.0-alpha.3

Everything below is measured against 0.1.0-alpha.2. Existing scripts behave the same, except scripts that use the OpenCV plugin, or `round` from the Math plugin on a value ending in .5.

### Breaking: plugins and hosts

- The OpenCV plugin puts everything under `cv`: `cv_canny(...)` is now `cv.canny(...)`, `Mat()` is now `cv.Mat()` and `ColorConversionCodes.BGR2GRAY` is now `cv.ColorConversionCodes.BGR2GRAY`. The old names are gone.
- The Math plugin's `round` rounds halves away from zero: `round(2.5, 0)` is `3`, where alpha.2 gave `2` (halves went to the even neighbor). Its digits are optional now.
- `AddBuiltIn` and `AddType` throw `ArgumentException` for a dotted name with a part that isn't an identifier, like `camera.2d`. alpha.2 accepted it, but scripts could never reach it.

### Added

**Hosts**
- Dotted built-in names: `config.AddBuiltIn("camera.tools.scale", ...)` puts `scale` in the namespace `camera.tools`, and scripts call it by its full name. Namespaces work with member access disabled, are read-only, and a script variable with the same name hides one. A name that is both a namespace and a built-in (`a` and `a.b`) throws `FishboneConfigurationException` at run and in `Describe()`. Completion, signature help and diagnostics follow namespaces.
- The plugin loader skips subfolders whose name starts with a dot, subfolders holding a `.remove` file, and native DLLs.

**Plugins**
- `Fishbone.Plugins.Dotnet` puts every public type of the .NET runtime into scripts under its full name, like `System.IO.File.ReadAllText(path)` or `System.Net.Sockets.TcpClient("127.0.0.1", port)`. Generic and nested types are left out. It gives scripts files, network and processes, so only add it where the scripts are trusted.
- `Fishbone.Plugins.Halcon26111`, the HALCON plugin for HALCON 26.11. The 24.11 plugin stays for existing projects.
- The Math plugin gained `random(min, max)`, `exp`, `log`, `log10`, `floor`, `ceil`, `sign`, `clamp`, `hypot`, `sin`, `cos`, `tan`, `asin`, `acos`, `atan`, `atan2`, `radians` and `degrees`.

**SpineIDE**
- **Insert > Manage plugins...** installs, updates and removes `Fishbone.Plugins.*` packages from nuget.org.
- **Insert > Browse built-ins...** (Ctrl+.) lists every name a script has in scope, with each overload's arguments. While a host's script is attached it lists the host's names.
- Insert menu with code snippets: variables, lists and dictionaries, if/else, loops, functions, out arguments and try/catch.
- Find and replace (Ctrl+F, Ctrl+H, F3, Shift+F3), go to line (Ctrl+G), brace highlighting, move lines (Alt+Up/Down), toggle comments (Ctrl+/), and highlighting of other occurrences of the word at the caret. The Edit menu lists them all.
- The variables view has Name, Type and Value columns.
- SpineIDE and `fishbone-dap` run on the newest .NET installed (.NET 10 where there is one), still with .NET 8 as the minimum.

### Fixed

- `return`, `break` and `continue` no longer throw exceptions inside the interpreter, which makes them 7 to 12 times faster.
- Closing a finished debug session no longer waits a second for the host.

## 0.1.0-alpha.2

This release changes what some existing scripts and hosts do. Everything below is measured against the published 0.1.0-alpha.1. From this release on, syntax follows the [syntax stability rules](README.md#syntax-stability).

### Breaking: language

| Script | alpha.1 | alpha.2 |
|---|---|---|
| `let d = {};` | an empty dictionary | parse error. Write `{:}` |
| `3.7 as int`, `-2.7 as int` | `4`, `-3` (rounded) | `3`, `-2` (truncated toward zero, like C#) |
| `"42" as int`, `"12.5" as double`, `42 as string` | `42`, `12.5`, `"42"` | `null`. `as` doesn't parse text, use `int.Parse("42")` |
| `2147483647 + 1` | `-2147483648` (wrapped around) | runtime error. Use `as long` for bigger values |
| `for (i in 0, 3)` | `i` is a `double` | `i` is an `int` (a `long` or `double` only when the range is) |
| `for (i in 0, 1, 0.1)` | runs 11 times | runs 10 times. Each value is `start + k * step` |
| `for (i in 0, 10, 0)`, `for (i in 0, 10, -1)` | never ends | runtime error |
| `break` or `continue` outside a loop, `return` outside a function | runs, or fails when reached | parse error |
| `let int = 5;` (any C# type keyword as a name) | allowed | parse error. Also for functions, parameters, loop and `catch` variables, and `out` targets |

Arguments to .NET calls convert strictly now. A conversion that loses or invents information fails with an error that names the function, the argument and both types:

| Argument | Parameter | alpha.1 | alpha.2 |
|---|---|---|---|
| `2.5` | `int` | `2` | error |
| `2.0` | `int` | `2` | `2` (a whole double still converts) |
| `"3"` | `int` | `3` | error |
| `5` | `string` | `"5"` | error |
| `"Monday"` | an enum | `Monday` | error. An integer still converts |
| `1` | `bool` | `true` | error |
| `null` | `int` (any value type) | `0` | error |
| `[1, 2]` | `List<int>`, `int[]` | error | converts |

Equality now compares every .NET number type by value, so a `float` or `decimal` from .NET equals the same `int`, and `"A"[0] == 65` is `true`. alpha.1 only did that for `int`, `long` and `double`.

### Breaking: hosts and plugins

- `FishboneConfiguration.AddBuiltIn`, `AddValue` and `AddType` throw `ArgumentException` for a reserved type name like `int` or `string`.
- `HalconProcedurePlugin(string)` became `HalconProcedurePlugin(params string[])`. Source compatible, but code compiled against alpha.1 has to be rebuilt.
- `HalconProcedurePlugin.Register` throws `FishboneConfigurationException` for a missing folder, and for a procedure named like an existing built-in or found in two folders. Its `Names` lists the clashing names.
- HALCON operator names come from HALCON itself. 152 operators with a digit group gained an underscore, for example `find_data_code2d` is now `find_data_code_2d`, `read_object_model3d` is now `read_object_model_3d` and `affine_trans_point2d` is now `affine_trans_point_2d`.
- `FishboneDebugAdapterSession` and `DebugSnapshotHandles` take an optional `FishboneConfiguration` in their constructors. `BreakpointCoordinator.RemoveBreakpoint(int)` and `LastResumeWasSuccessful` were removed.
- SpineIDE is a native Win32 app now, without Avalonia, and Windows only. There's no `Fishbone.SpineIDE.linux-x64` package for this release; a Linux version is planned.
- In SpineIDE, a Continue that reaches the end of the script ends the debug session. Only stepping off the last line still stops there with the final values.

### Added

**Language**
- Member assignment: `obj.Value = x`, `box.Count += 1`.
- Static members and enum values on registered types and C# type names: `int.Parse("42")`, `DayOfWeek.Monday`.
- Calling a delegate stored in a variable directly.
- Calling a registered struct with no arguments gives its default value, like `new Point()` in C#.
- `as` works with every C# type name (`as byte`, `as long`, `as char`...), and gives `null` when the value is out of range. alpha.1 only had `int`, `double`, `string` and `bool`.
- Array casts: `[1, 2] as int[]`.

**Hosts**
- `FishboneConfiguration.Describe()` lists everything a configuration puts into scripts.
- `FishboneAnalysis.Analyze(...)` gives diagnostics, completions and signature help without running the script.
- `FishboneExpression.Evaluate` evaluates one expression against an environment.
- `FishboneConfigurationException` for configuration setup errors.
- Packages target both `net8.0` and `net10.0`. SpineIDE and `fishbone-dap` run on .NET 8, or on the newest installed runtime when 8 isn't there.

**Debugger**
- `AddVisualizer` shows a .NET type as an image while paused, with regions and contours drawn over it. Its optional `children` splits a value that holds several images into one child per image.
- The debug adapter answers `evaluate` and `completions`, so watches work in any DAP client.
- `RunDebuggableAsync` with `OpenIde` reuses an idle SpineIDE window instead of opening a new one.

**Plugins**
- `HalconProcedurePlugin` takes several folders, and a procedure can call procedures from any of them.
- `HalconProcedurePlugin.Reload(...)` picks up procedure files that were added or edited on disk. Registering doesn't reload them by itself.
- The HALCON plugin shows images, regions and XLD contours in the debugger, and the OpenCV plugin shows `Mat`s.

**SpineIDE**
- Watches with completion and parameter tips.
- An image preview with zoom, pan and full screen. Checked variables stack over it: one image with regions and contours on top. Images inside lists, dictionaries and image arrays can be checked too.
- Completion, parameter tips and diagnostics in the editor.

### Fixed

- HALCON handles, like dictionaries, survive a script. Two or more handles collected with `tuple_concat` came back as strings, so the next operator given them failed with "wrong type of control parameter". Each handle in such a list is now a one-element `HTuple`.
