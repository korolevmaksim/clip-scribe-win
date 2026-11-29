# ClipScribe for Windows

ClipScribe records dictation and meetings from the Windows notification area. It runs on Windows 11 x64.

## Run

Open `ClipScribe.exe` from the release folder. Keep the other files in the same folder. This build uses the .NET 10 Desktop Runtime for x64.

1. Open **Settings → Models & keys** and connect a service. Choose the model for each job there. **Refresh models** verifies keys on services with an available model catalog. The model field also accepts a custom model ID.
2. Press **Ctrl+Alt+Space** to start and finish a dictation. If Windows reserves that combination, choose another in **Settings → Shortcuts**. **Escape** cancels an active dictation.
3. In **AI actions**, edit Translate or Prompt-Ready, create a custom action, or give an action its own model and selection shortcut. Use an action on a saved transcript from Dictations or the result panel.
4. Use **Record meeting** to save microphone and system audio locally. Open the meeting to transcribe, compare versions, summarize, ask questions or export. Live captions are opt-in and stream audio to their own configured service.

Dictations and Journal entries use SQLite. Settings, recordings and meeting versions live under `%LOCALAPPDATA%\ClipScribe`. API keys are protected by Windows DPAPI under the current user account. Auto-paste checks the original window and available text-field identity. It leaves the result on the clipboard if Windows prevents delivery. Some Windows clipboard formats cannot be safely restored.

To update an installed copy, run Setup. If ClipScribe is open, Setup asks whether it can close the app before replacing its files. For a portable copy, exit ClipScribe from its tray menu and replace the files in its release folder. Keep `%LOCALAPPDATA%\ClipScribe`. ClipScribe reads the existing settings and API keys under the same Windows account. Reuse the same release folder if launch at login is enabled.

For an unattended update, pass `/CLOSEAPPLICATIONS` to allow Setup to close a running copy of ClipScribe.

Meeting originals are separate WAV files. The original-audio ZIP contains those files and an audio-only manifest. A meeting can use title and attendee names from a local `.ics` file. It reads individual event instances and does not expand recurrence rules. Playback and audio sources depend on the devices Windows exposes. Live text and processed transcripts are saved separately.

## Build and check

The repository uses the .NET 10 SDK.

```powershell
dotnet build src/ClipScribe/ClipScribe.csproj
dotnet publish src/ClipScribe/ClipScribe.csproj -c Release -o artifacts/ClipScribe-win-x64
```

To build the self-contained Windows x64 installer, use Inno Setup 6 and publish to an empty installer staging directory.

```powershell
$version = '1.0.2'
dotnet publish src/ClipScribe/ClipScribe.csproj -c Release -r win-x64 --self-contained true -p:Version=$version -o artifacts/installer-publish
ISCC.exe "/DAppVersion=$version" installer/ClipScribe.iss
```

Run the offline checks in the workspace. They use synthetic audio, temporary data and fake provider responses.

```powershell
dotnet src/ClipScribe/bin/Debug/net10.0-windows10.0.22000.0/ClipScribe.dll --self-test .tools/qa/report.txt
Get-Content -LiteralPath .tools/qa/report.txt
```

The separate credential integration check uses a synthetic key and requires a Windows process with access to its user profile.

```powershell
dotnet src/ClipScribe/bin/Debug/net10.0-windows10.0.22000.0/ClipScribe.dll --self-test-dpapi .tools/qa/dpapi-report.txt
```

Physical audio devices, Windows clipboard delivery in third-party apps and live service connections require interactive acceptance.
