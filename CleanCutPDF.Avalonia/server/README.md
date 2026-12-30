# CleanCutPDF server

A small web server, separate from the desktop app, for:

- **License requests:** "Request a License" on the app's lock screen, approved or rejected on the admin page.
- **Feedback:** messages, screenshots, and sample files from the app's Feedback page, and your replies to them.
- **The admin page** (`/admin/`) for both, plus revoking licenses and the audit log.

The app shows Request a License and Feedback only when it knows this server's address (`<CleanCutServerUrl>` in `Directory.Build.props`).

## Try it on this computer

From `CleanCutPDF.Avalonia`, once, choose an admin password (at least 12 characters):

```powershell
dotnet run --project server/CleanCutPDF.Server -- set-password
```

Start the server, and leave the window open:

```powershell
dotnet run --project server/CleanCutPDF.Server
```

Open <http://127.0.0.1:5080/admin/>. In a second PowerShell window, start a test copy of the app that
uses this server and a throwaway data folder:

```powershell
$env:CLEANCUTPDF_SERVER = "http://127.0.0.1:5080"
$env:CLEANCUTPDF_LICENSE_LIST = "http://127.0.0.1:5080/licenses.json"
$env:CLEANCUTPDF_DATA_DIR = "$env:TEMP\cleancut-try"
dotnet run --project src/CleanCutPDF.App
```

If this computer has a CleanCutPDF 1.x license, the app copies it and starts unlocked. Use Settings ›
Remove License in the test copy to see the lock screen (1.x is not affected).

By default nothing leaves the computer: approved keys go into a **local test list**
(`~/.cleancutpdf-server/licenses.json`), not the real one. `CLEANCUTPDF_LICENSE_LIST` works only in debug
builds, so an installed copy can never be pointed at another list.

## Running it from your own computer

The server does not have to be on all the time. While it is off, the app keeps feedback and license requests
on the sender's computer. It asks whether the server is on at every start and every few minutes while something waits,
then sends by itself. (The app has to be open for that.)

**Only the computer with the server needs [Tailscale](https://tailscale.com/download)** (installed and signed in).
Its Funnel feature gives the server a public `https://` address. Everyone else just uses CleanCutPDF.

1. **Pick the computer's name.** It becomes part of the public address
   (`https://<computer>.<tailnet>.ts.net/`). To use another name, rename the computer in the Tailscale admin
   console first; changing it later means a new version of the app.
2. **Make a GitHub token** (needed to approve real licenses; feedback works without it): a fine-grained personal
   access token limited to the `CleanCutPDF` repository with **Contents: Read and write** and nothing else.
   Note its end date. Branch rules on `master1` must allow it to commit.
3. **Double-click `Start Server.cmd`.** The first time, it asks for an admin password and the token, and Tailscale prints
   a link where you allow Funnel. Answer `y` when it offers to put the address into `Directory.Build.props`.
4. **Give the app the address:** build with `packaging\build-installer.ps1 -WriteManifest` and release that version.
5. From then on, double-click `Start Server.cmd` whenever you want to be online, and close the window to go offline.

Try one request from start to finish before announcing it, and revoke that license afterwards.

The admin page works only in a browser on the computer with the server; through the public address it does not
exist. The token is encrypted by Windows for your account (`~/.cleancutpdf-server/github-token.txt`). Enter a new
one with `start-server.ps1 -SetToken`.

## Hosting it somewhere else

The server listens on `127.0.0.1` only and refuses plain HTTP from anywhere else. Put an HTTPS reverse proxy (Caddy,
nginx, IIS, or a tunnel) on the same computer in front of `http://127.0.0.1:5080`, and set these environment variables
(never in a file in this repository):

| Variable | Value |
|---|---|
| `CLEANCUT_GITHUB_TOKEN` | the token |
| `CleanCut__Publisher` | `GitHub` |
| `CleanCut__BehindProxy` | `true` |
| `CleanCut__AdminOnThisComputerOnly` | `false` to open the admin page to the internet (behind the password) |
| `AllowedHosts` | the public host name, for example `cleancut.example.com` |
| `CleanCut__DataDirectory` | a private folder that is backed up (default `~/.cleancutpdf-server`) |

Publish with `dotnet publish server/CleanCutPDF.Server -c Release -o <folder>`, run `CleanCutPDF.Server set-password`
as the account it runs under, then run `CleanCutPDF.Server` as a service. Set `<CleanCutServerUrl>` in
`Directory.Build.props` to `https://<host>/` and release a new version of the app.

## How it works

**Keys.** The server generates a random key (about 123 bits) and puts only its SHA-256 hash, the
"Licensed to" name, and the end date in `licenses.json`. For the
requester it is encrypted with a public key the app made for that one request; only that computer can open
it, and the server deletes that copy once the app confirms the key works.

The admin page can **Show** and **Copy** a key later. For that the server keeps it in `keys.json`, encrypted by Windows
for the account the server runs under (on other systems, only file permissions protect it). Every look is in the
audit log. A copy of the data folder on another computer or account cannot open the keys. For a license from before
keys were kept, choose **Add Key** and enter its key once. **Replace Key** makes a new key and removes the old
one in the same update; a replaced or revoked key is deleted.

**Replace Key** normally also moves the apps: `licenses.json` gets a "replaced" note (old hash → new hash), and
CleanCutPDF 2.0.1 or newer switches by itself at its next start, or within an hour while open. The server does not have
to be on for that. The old key can no longer be entered. Untick the box when someone who should not have the license uses
it: then every computer needs the new key. CleanCutPDF 1.x and 2.0.0 cannot switch by themselves.

**Rename** changes the "Licensed to" name. The key keeps working, and the app shows the new name at its next
start, or within an hour while open.

**Approving.** A second approval of the same request is refused. If the same email already has an active
license, the admin has to confirm. The pending key's hash is saved before GitHub is contacted, so if the
connection breaks in the middle the request is marked and **Finish** checks the list to settle it. Edits made
to `licenses.json` by hand are kept.

**Who can do what.** The app can hand in a request or feedback and ask about its own request with a secret
only it has. End date, status, and everything else about a license are decided on the server; extra fields
in a request are ignored. Every admin call is checked on the server: a session cookie scripts cannot read
(30 minutes idle, 12 hours at most) plus a token for every change. Five wrong passwords lock that address
out for 15 minutes. The password is stored as a PBKDF2 hash.

**Replying to feedback.** **Reply…** on a message sends an answer to the computer it came from. Each computer makes a
random secret and sends only its hash with the feedback; the app collects its replies with the secret. The server does
not learn which computer or license it is. The app looks at every start, every 10 minutes while open, and when the
Feedback page is opened; the reply waits on the server until then ("not picked up by the app yet"). Messages from
versions before 2.0.2 cannot be answered.

**Limits.** 20 submissions per hour and address; five attachments of 15 MB each (40 MB together; PNG, JPEG,
PDF, or text, checked by content); 2 GB of attachments in all.

**Data folder:** `state.json` (requests and feedback), `attachments/`, `audit.jsonl` (every request,
decision, and sign-in), `admin.json` (password hash), `keys.json` and
`protection/` (encrypted license keys; keep both together). Feedback can contain client information, so
restrict access to the folder and delete feedback when it is done.

**Timing.** GitHub can serve the old `licenses.json` for about five minutes. An approved app waits
and unlocks by itself. A revoked license stops working at that computer's next start, or within an hour while open.
