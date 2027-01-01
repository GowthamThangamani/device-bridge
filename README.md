# Device Bridge

Device Bridge is a cross-device task relay. It connects a native Android app to a Windows host
through an authenticated Node.js relay. Normal text and MCP tasks use Copilot CLI; visual desktop
tasks use direct OpenAI Responses API calls with GPT-6 Luna.

The local app flows and relay API are implemented. The production relay is live at
`https://relay.rithamic.co.in`, and its HTTPS health check passes. Physical-phone end-to-end testing
remains pending. The side-by-side debug Android build does not include Firebase client
configuration, so it polls for updates while the app is open and does not receive background push.

## How it works

1. Register the Windows host with the HTTPS relay. The host stores its bearer token encrypted with
   Windows DPAPI for the current user and creates a one-time pairing QR code containing the relay
   URL and code.
2. In the Android app, scan that QR code to fill in the URL and code, or enter them manually.
   Android stores its token encrypted with Android Keystore. Pairing codes expire after ten minutes;
   one host can pair up to three phones.
3. The Windows host polls for phone requests. Normal text and MCP tasks use the selected approved
   workspace and Copilot CLI with `gpt-6-luna`, `max` reasoning effort, and `--allow-all`.
   Follow-up phone instructions resume the selected Copilot CLI session. The Android app's
   **Copilot sessions** page shows saved task history and lets you select an earlier conversation.
4. Each phone can have only one queued or running task at a time. When it ends, the relay records
   the result and the app reports the handoff; the composer is re-enabled for your next instruction.
   The selected session stays open after completion, and task prompts, summaries, and streamed output
   remain available in session history. Use **Continue this session** to switch back to a saved
   conversation; tasks already queued or running must finish first. **Close Copilot session** clears
   the current selection so the next instruction starts a new session.
5. Copilot's final response is returned to the phone's recent activity along with the task status.
   Use **Stop task** on the active-task card to terminate the current Copilot process and its child
   tool processes; queued tasks can also be cancelled before they start.
6. Copilot can call `request_mobile_input` to ask the paired Android app a concise question and wait
   up to five minutes. If it expires, the task should continue with a reversible assumption or stop
   at a safe checkpoint rather than repeat the same question. `send_mobile_update` records updates.
7. Screenshot requests capture all monitors only when explicitly requested. The relay stores the
   PNG for up to 24 hours; screenshots are limited to 25 MiB and can only be fetched by a paired
   phone for that host.
8. Desktop-control tasks send each fresh screenshot, the original task, and the latest action
   outcome directly to OpenAI's Responses API using `gpt-6-luna` with low reasoning effort. The
   host streams the plan, validates one action at a time, and retains phone approval, foreground
   checks, and task-scoped Approve All.

The mobile API accepts text/MCP tasks, desktop-control tasks, and screenshot requests; it has no
arbitrary PowerShell or shell-command endpoint. Desktop tasks send only validated, one-at-a-time
input actions through the visible Windows session. Phone-submitted text/MCP tasks use `--allow-all`,
which permits all Copilot tools, file paths, and URLs available to the Windows user. The separate
visible console keeps the CLI's normal interactive permissions and is not part of the phone task
handoff. CLI child processes do not inherit `OPENAI_API_KEY` and receive scoped MCP tokens; a
phone-task token is revoked when that task finishes. These measures are not an OS security boundary:
a same-user process can still access other files and credentials available to that Windows account.
The selected workspace and desktop controls are not sandboxes.

## Components

- `app/`: native Android client for pairing, Copilot session history and continuation, questions and
  answers, activity, screenshot requests, and screenshot viewing.
- `windows/AgentBridge.Windows/`: WPF host for workspace selection, Copilot CLI, relay pairing,
  polling, direct Luna desktop planning, live logs, and screenshot upload. Click **View live log**
  for a dark, scrolling view of host activity and planner output.
- `relay/`: SQLite-backed REST relay and Streamable HTTP MCP server.
- `scripts/run-copilot.ps1`: invokes the installed `copilot` command with the selected model,
  allow-all permissions, and optional scoped relay MCP configuration.

The Windows host requires PowerShell 7 (`pwsh.exe`) and the Copilot CLI on `PATH` for text and MCP
tasks. Desktop-control tasks use the OpenAI API directly and require `OPENAI_API_KEY` in the
Windows host process environment. The API key is not stored by Device Bridge. Desktop task
instructions, foreground metadata, previous outcomes, and screenshots are sent to OpenAI; ordinary
screenshot requests remain on the relay path.

To check API access without running a desktop task, set `OPENAI_API_KEY` in the Windows user
environment, open a new PowerShell window, and run:

```powershell
.\scripts\test-openai-luna.ps1
```

This is a one-shot connectivity check only. The desktop-control loop makes its API requests
in-process and does not launch a CLI subprocess.

The host token is stored locally with Windows DPAPI. The MCP bearer configuration is written to a
temporary file in the user's local application data directory while Copilot runs, then deleted
when the process exits. Android tokens are protected by Android Keystore. The relay stores token
hashes, not bearer tokens.

## Build and test

From the repository root:

```powershell
.\gradlew.bat --console=plain lintDebug assembleDebug
dotnet build .\windows\AgentBridge.Windows\AgentBridge.Windows.csproj
Set-Location .\relay
npm ci
npm test
```

Run the relay locally with `npm start` from `relay/`. By default it binds to `127.0.0.1:8080` and
stores its SQLite database and screenshots under `relay/data/`. The Android app requires an HTTPS
relay URL, so local HTTP is not suitable for pairing from the phone.

For production, keep the relay bound to localhost behind an HTTPS reverse proxy. Set `NODE_ENV` to
`production`, configure `HOST`, `PORT`, and `DATA_DIR` for the service, and have the proxy forward
the HTTPS protocol header. Keep the database and screenshot directory on persistent storage with
restricted filesystem permissions.

## Production relay deployment

Production relay deployment is managed from the private `Rithamic/deployments` repository. Use its
Device Bridge relay workflow and follow its deployment skill; run validation before deployment and
deploy only after explicit approval. The relay serves `https://relay.rithamic.co.in` as an isolated
systemd service with persistent data under `/var/lib/device-bridge` and HTTPS through Nginx/Certbot.

## Firebase push notifications

Foreground inbox polling works without Firebase. Background push requires a Firebase project,
local `app/google-services.json`, and a server-side Firebase service-account file referenced by
`GOOGLE_APPLICATION_CREDENTIALS`. These files and paths must remain outside source control.
Firebase Cloud Messaging does not require Cloud Functions; do not deploy Cloud Functions for this
project.

Without Firebase configuration, Android will receive questions and updates while the app is open
and polling. Background alerts will not be available.

## Install on a physical Android phone

The app supports Android 8.0 (API 26) and later. To install a local debug build beside the
signed production app, set a version code greater than the debug copy already on the phone and
build the side-by-side APK (no emulator is needed):

```powershell
$env:DEVICE_BRIDGE_VERSION_CODE = '7'
.\gradlew.bat --console=plain -PdeviceBridgeSideBySideDebug=true lintDebug assembleDebug
```

Enable Developer options and USB debugging on the phone, connect it to the PC, approve the USB
debugging prompt, and confirm `adb devices -l` lists the phone with status `device`. Install the
debug-signed APK with:

```powershell
adb install -r .\app\build\outputs\apk\debug\app-debug.apk
```

The side-by-side option uses the `in.co.rithamic.devicebridge.debug` package and omits the
production Firebase client configuration. Foreground polling works, but background push alerts
are unavailable in this local debug app.

The APK is written to `app/build/outputs/apk/debug/app-debug.apk`. Start the Windows host from the
repository root:

```powershell
dotnet run --project .\windows\AgentBridge.Windows\AgentBridge.Windows.csproj
```

In the Windows app, enter `https://relay.rithamic.co.in`, register the host, and copy its one-time
pairing code. In **Device Bridge** on the phone, tap **Pair device**, enter that relay URL and code,
then connect. Pairing codes expire after ten minutes. Keep the Windows host running. Text/MCP
tasks require an approved workspace and Copilot CLI; desktop-control tasks require desktop control
enabled in the host and `OPENAI_API_KEY`.

To test the round trip, send a harmless read-only task from the phone and confirm its completion
appears in **Recent activity**. To test question-and-answer, ask Copilot to use
`request_mobile_input` for a question and wait; answer it in the phone app and confirm Copilot
resumes. Keep the phone app open during this test: background push alerts are unavailable until
Firebase is configured.

## Google Play publishing

The Play listing uses the display name `Device Bridge` and application ID
`in.co.rithamic.devicebridge`. A signed Android App Bundle requires a separate upload keystore;
the Play service-account JSON only authorizes Publisher API calls. Keep both out of this public
repository and store CI values only in the private publishing environment.

Create the app entry in Play Console, opt into Play App Signing, and upload the first signed AAB
manually through the Console. After that initial upload, the private manual workflow can validate a
signed bundle or publish it to the internal-testing track. Supply an unused version code higher
than every previously uploaded bundle and increment the workflow's version-code input for each
upload. The `device-bridge-play` environment supplies the Firebase Android config, upload keystore
and passwords, and the `PLAY_STORE_JSON_KEY` service-account credential.

## Public-repository hygiene

Do not commit Firebase configuration, service-account credentials, tokens, signing keys,
certificates, deployment secrets, relay data, or screenshots. `.gitignore` excludes common local
secret and build-output files. Review changes and scan the repository before publishing.
