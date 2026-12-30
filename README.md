# Device Bridge

Device Bridge is a cross-device task relay. Its initial integration connects a native Android app
to a Windows Copilot CLI host through an authenticated Node.js relay. The phone can submit tasks,
request a desktop screenshot, and answer questions sent through MCP.

The local app flows and relay API are implemented. A public relay deployment, Firebase project
configuration, and physical-phone end-to-end test are still pending.

## How it works

1. Register the Windows host with the HTTPS relay. The host stores its bearer token encrypted with
   Windows DPAPI for the current user and displays a one-time pairing code.
2. Pair the Android app using that code. Android stores its token encrypted with Android Keystore.
   Pairing codes expire after ten minutes; one host can pair up to three phones.
3. Select an approved workspace in the Windows app. It polls for phone requests and passes
   instructions to Copilot CLI with `gpt-6-luna` and `max` reasoning effort.
4. Copilot can call the `request_mobile_input` MCP tool and wait up to 30 minutes for a phone
   response. The `send_mobile_update` tool records completion or stuck updates.
5. Screenshot requests capture all monitors only when explicitly requested. The relay stores the
   PNG for up to 24 hours; screenshots are limited to 25 MiB and can only be fetched by a paired
   phone for that host.

The mobile API accepts only Copilot instructions and screenshot requests. It has no arbitrary
PowerShell or shell-command endpoint. Copilot's normal CLI permissions remain in effect; selecting
a workspace is not an OS sandbox.

## Components

- `app/`: native Android client for pairing, task submission, questions and answers, activity,
  screenshot requests, and screenshot viewing.
- `windows/AgentBridge.Windows/`: WPF host for workspace selection, Copilot CLI, relay pairing,
  polling, and screenshot upload.
- `relay/`: SQLite-backed REST relay and Streamable HTTP MCP server.
- `scripts/run-copilot.ps1`: invokes the installed `copilot` command with the selected model and
  optional relay MCP configuration.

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
commit. The default mode only validates the target; select `deploy` to install the relay as an
isolated systemd service with persistent data under `/var/lib/device-bridge` and HTTPS through
Nginx/Certbot.

## Firebase push notifications

Foreground inbox polling works without Firebase. Background push requires a Firebase project,
local `app/google-services.json`, and a server-side Firebase service-account file referenced by
`GOOGLE_APPLICATION_CREDENTIALS`. These files and paths must remain outside source control.
Firebase Cloud Messaging does not require Cloud Functions; do not deploy Cloud Functions for this
project.

Without Firebase configuration, Android will receive questions and updates while the app is open
and polling. Background alerts will not be available.

## Install on a physical Android phone

1. Enable Developer options and USB debugging on the phone, connect it to the PC, and approve the
   USB debugging prompt.
2. Confirm `adb devices -l` lists the phone with status `device`.
3. Run `.\gradlew.bat installDebug` from the repository root and open **Copilot Communicator**.
4. In the Windows host, enter the HTTPS relay URL, register the host, and copy the displayed
   pairing code into the Android app.
5. Choose the Windows workspace. The host must remain open and signed in to Copilot CLI to process
   mobile requests.

The debug APK is written to `app/build/outputs/apk/debug/app-debug.apk`. A Firebase configuration
is required only for background push, not for foreground polling or pairing.

## Public-repository hygiene

Do not commit Firebase configuration, service-account credentials, tokens, signing keys,
certificates, deployment secrets, relay data, or screenshots. `.gitignore` excludes common local
secret and build-output files. Review changes and scan the repository before publishing.
