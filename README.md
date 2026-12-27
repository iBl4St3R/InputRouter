# InputRouter

One keyboard, mouse and clipboard for two Windows PCs on the same local network. Press **Scroll Lock** to switch between them. The tray icon shows which one you control: blue = this computer, red = the other one.

The user interface is in Polish; the labels are given in brackets below.

## Features

- **Keyboard and mouse:** also works on the other computer's login screen and in UAC prompts.
- **Shared clipboard, both ways:**
  - Text (including formatted text) and pictures, such as screenshots and snips, go over as soon as they are copied.
  - Files and folders are sent when you switch to the other computer. They can be pasted once the whole transfer is done; the tray icon shows the progress.
- **Encrypted:** both computers share a key created on first run. The firewall rule on the other computer only accepts connections from the local network.

## Requirements

- Windows on both computers, with .NET Framework 4.8
- For installing on the other computer: an SSH server running there, an administrator account, and the OpenSSH client on this computer
- Only for building it yourself: the .NET SDK

## Installation

1. Download the RAR from the [latest release](https://github.com/iBl4St3R/InputRouter/releases/latest) and unpack it, or build the program yourself (see Development). Run `InputRouter.exe` on the computer with the keyboard and mouse.
2. Open the options from the tray icon (*Opcje…*) and enter the other computer's address (*Adres drugiego komputera*) and SSH user (*Użytkownik SSH*).
3. Click *Zainstaluj na drugim komputerze…* and type the SSH password when asked (twice). This copies the program over and sets up the `InputRouterAgent` service.

**Updating:** quit the running program (*Zakończ*), build, and run `dist\InputRouter.exe`. If autostart is on, it replaces the copy in `C:\Program Files\InputRouter`. Then repeat step 3 to update the other computer.

**Removing the agent:** on the other computer, run `"C:\Program Files\InputRouter\InputRouter.exe" --uninstall-agent` as administrator.

## Options

| Option | Label | Default |
| --- | --- | --- |
| Port (TCP) | *Port* | 24850 |
| Start with Windows | *Uruchamiaj z systemem* | on |
| Shared clipboard | *Wspólny schowek* | on |
| Size limit for copied files | *Limit kopiowanych plików (GB)* | 10 GB |

After changing the port, install on the other computer again.

## Files

| What | Where |
| --- | --- |
| Settings, including the shared key (keep it private) | `%APPDATA%\InputRouter\config.ini` |
| Received files, removed about an hour after they leave the clipboard | `%LOCALAPPDATA%\InputRouter\Clip` |
| Agent log on the other computer; for the clipboard it lists formats, sizes and the program they came from, never contents | `C:\Program Files\InputRouter\agent.log` |

## Limitations

- Attachments copied straight out of programs such as Outlook are not transferred; save them as files first.
- Received files lose the "downloaded from the Internet" mark.

## Development

```
dotnet build InputRouter.csproj -c Release -o dist
```

All tests (these take over the keyboard and mouse for a few seconds, so quit InputRouter first):

```
dotnet run --project tests
```

Only the tests that leave the keyboard and mouse alone:

```
dotnet run --project tests -- clip big real old
```
