# Lenovo Keyboard Backlight Control

A small C# utility that uses Lenovo's own Vantage APIs to programmatically control keyboard backlight settings on supported Lenovo laptops.

## Levels

| Mode | Description |
|--------|-------------|
| Off | Keyboard backlight off |
| Auto | Backlight automatically turns off after inactivity |
| Level_1 | Low brightness |
| Level_2 | High brightness |

On the tested system, setting the mode to `Level_1` or `Level_2` keeps the keyboard backlight illuminated continuously.

## Building

Requires Windows, Lenovo Vantage and the .NET 8 SDK or later. Running the result needs the .NET 8 runtime.

```powershell
dotnet build -c Release
```

The program is written to `bin\Release\net8.0-windows\KeyboardBacklight.exe`.

## Usage

```text
KeyboardBacklight                    Set Level_1 once and verify
KeyboardBacklight --level Level_2    Set a different level
KeyboardBacklight --watch            Stay running and keep the level applied
KeyboardBacklight --list             Print the current keyboard settings
```

| Option | Description |
|--------|-------------|
| `--level <name>` | Level to set (default: `Level_1`) |
| `--watch` | Stay running; re-apply after wake/unlock and whenever the level changes |
| `--interval <sec>` | How often watch mode checks the level (default: 30, range: 5-86400) |
| `--list` | Print the current keyboard settings and exit |
| `--addin-dir <path>` | Use a specific add-in folder instead of the newest one found |
| `--require-signed` | Refuse to run unless the add-in DLLs pass the signature check |
| `-h`, `--help` | Show help |

| Exit code | Meaning |
|--------|-------------|
| 0 | OK |
| 1 | Error |
| 2 | Bad arguments |
| 3 | Level was set, but the keyboard reported a different one afterwards |

### Watch mode

- It checks the level when the PC resumes, the display turns on or you unlock, and at every interval.
- It overrides manual changes: if you change the backlight with the keyboard shortcut or Vantage, the chosen level is put back at the next check.
- It runs in a console window, which has to stay open. Press Ctrl+C to stop it.

### Signature check

Before loading anything, the program asks Windows to verify the signature of every DLL in the add-in folder. The two DLLs it uses directly must be signed by Lenovo; the others need a valid signature from any publisher Windows trusts. Problems are shown as warnings unless `--require-signed` is used, which stops the program instead. Certificate revocation is not checked.

## How It Works

The program:

1. Finds the newest add-in version under `C:\ProgramData\Lenovo\Vantage\Addins\IdeaNotebookAddin`
2. Checks the signatures, then loads `IdeaNotebookAddin.dll` and `KeyboardContract.dll`
3. Creates a `KeyboardSettingsRequest` with `KeyboardBacklightStatus` set to the chosen level
4. Calls Lenovo's internal `SetBacklightStatus()`
5. Reads the settings back with `GetKeyboardSettings()` to verify the change

This approach uses Lenovo's own software and firmware interfaces rather than simulating key presses or modifying registry values.

## Compatibility

Tested on a Lenovo IdeaPad Slim 5 14AGP11 (83S1) using Lenovo Vantage.

### Likely Compatible

- Recent IdeaPad laptops
- IdeaPad Slim series
- Some Yoga models
- Other consumer Lenovo laptops using Lenovo Vantage and the `IdeaNotebookAddin` architecture

### May Not Work

- ThinkPads
- Older Lenovo laptops
- Systems using Commercial Vantage
- Systems without `IdeaNotebookAddin.dll` and `KeyboardContract.dll`

The program depends on Lenovo's internal Vantage APIs and is not intended as a universal Lenovo backlight controller.

## Disclaimer

This project relies on undocumented Lenovo components discovered through runtime inspection of Lenovo Vantage. Future Lenovo updates may change or remove these APIs.
