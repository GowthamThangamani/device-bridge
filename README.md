# Device Bridge

Device Bridge is a cross-device task relay. Its initial integration connects a native Android app
to a Windows Copilot CLI host through an authenticated Node.js relay. The phone can submit tasks,
request a desktop screenshot, and answer questions sent through MCP.

The local app flows and relay API are implemented. The production relay is live at
`https://relay.rithamic.co.in`, and its HTTPS health check passes. Physical-phone end-to-end testing
remains pending. Firebase push notifications are not configured, so Android polls for updates while
the app is open.

## How it works

1. Register the Windows host with the HTTPS relay. The host stores its bearer token encrypted with
   Windows DPAPI for the current user and creates a one-time pairing QR code containing the relay
   URL and code.
2. In the Android app, scan that QR code to fill in the URL and code, or enter them manually.
   Android stores its token encrypted with Android Keystore. Pairing codes expire after ten minutes;
   one host can pair up to three phones.
3. Select an approved workspace in the Windows app. It polls for phone requests and passes
   instructions to Copilot CLI with `gpt-6-luna` and `max` reasoning effort. Follow-up phone
   instructions resume the same Copilot CLI session.
4. The Android app keeps that session open until **Close Copilot session** is tapped. Tasks already
   queued or running will finish; the next instruction starts a new session.
5. Copilot's final response is returned to the phone's recent activity along with the task status.
6. Copilot can call the `request_mobile_input` MCP tool and wait up to 30 minutes for a phone
   response. The `send_mobile_update` tool records completion or stuck updates.
7. Screenshot requests capture all monitors only when explicitly requested. The relay stores the
   PNG for up to 24 hours; screenshots are limited to 25 MiB and can only be fetched by a paired
   phone for that host.

The mobile API accepts only Copilot instructions and screenshot requests. It has no arbitrary
PowerShell or shell-command endpoint. Copilot's normal CLI permissions remain in effect; selecting
a workspace is not an OS sandbox.

## Components

- `app/`: native Android client for pairing, continuous Copilot sessions, questions and answers,
  activity, screenshot requests, and screenshot viewing.
- `windows/AgentBridge.Windows/`: WPF host for workspace selection, Copilot CLI, relay pairing,
  polling, live logs, and screenshot upload. Click **View live log** for a dark, scrolling view of
  host activity and Copilot output.
- `relay/`: SQLite-backed REST relay and Streamable HTTP MCP server.
- `scripts/run-copilot.ps1`: invokes the installed `copilot` command with the selected model and
  optional relay MCP configuration.

The Windows host requires PowerShell 7 (`pwsh.exe`) and the Copilot CLI on `PATH`. It uses
PowerShell 7 to preserve multiword prompt arguments when invoking Copilot.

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

The reusable workflow at `.github/workflows/deploy-relay.yml` contains no deployment credentials.
Call it from a private `workflow_dispatch` workflow that passes `VM_HOST`, `VM_USER`, and
`VM_SSH_KEY` as secrets, plus a pinned relay-domain value and the target's pinned Ed25519 host
public key. Pin both the reusable workflow reference and `source_ref` to the same reviewed public
commit. A private repository provides the manual caller; run it in `validate` mode before selecting
`deploy`. The relay currently serves `https://relay.rithamic.co.in` as an isolated systemd service
with persistent data under `/var/lib/device-bridge` and HTTPS through Nginx/Certbot.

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
pairing code. In **Device Bridge** on the phone, tap **Pair device**, enter that relay URL
and code, then connect. Pairing codes expire after ten minutes. Keep the Windows host running and
signed in to Copilot CLI, with a workspace selected.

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
manually through the Console. After that initial upload, the private manual workflow can publish
subsequent AABs to the internal-testing track. The first bundle uses version code `1`; increase
the version code for every later upload. The workflow expects these private environment secrets:
`PLAY_SERVICE_ACCOUNT_JSON`, `ANDROID_UPLOAD_KEYSTORE_BASE64`,
`ANDROID_UPLOAD_KEYSTORE_PASSWORD`, `ANDROID_UPLOAD_KEY_ALIAS`, and
`ANDROID_UPLOAD_KEY_PASSWORD`.

## Public-repository hygiene

Do not commit Firebase configuration, service-account credentials, tokens, signing keys,
certificates, deployment secrets, relay data, or screenshots. `.gitignore` excludes common local
secret and build-output files. Review changes and scan the repository before publishing.
