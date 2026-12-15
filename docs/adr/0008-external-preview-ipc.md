# ADR-0008: Admit external preview requests through an App-owned pipe

- Status: Accepted
- Date: 2026-12-11

## Context

An external Windows file manager needs preview and selection-following without
pretending to be Explorer, injecting keys, or accessing a parser/host protocol.
The App already owns the bounded window pool and the authoritative preview
input lifecycle.

## Decision

The App listens in background mode, including normal tray startup, on the local
Win32 named pipe `\\.\pipe\QuickLook.Next.Preview.v1.<Windows user SID>.<decimal Windows process session ID>`.
The .NET server uses only the name `QuickLook.Next.Preview.v1.<SID>.<session>`;
its ACL permits the current user only. The distinct versioned endpoint is not
the original QuickLook pipe or any internal host pipe. The existing App
single-instance guard remains in force. No new runtime dependency is introduced.

An external client may launch the existing App executable with the sole
`--external-preview` argument (no path) when the listener is unavailable. This
suppresses the first-run welcome on that launch without marking it complete.
Ordinary startup is unchanged. A client should wait/retry connection within its
own bounded startup deadline; an occupied pipe is not an absent App.

One connection carries exactly one strict UTF-8, BOM-free line, with a maximum
of 131072 bytes **including** the terminator. `Toggle|<absolute Windows path>\n`
and `Switch|<absolute Windows path>\n` are case-sensitive; CRLF is also accepted.
Senders must close the connection after writing; there is no reply. A completed
write indicates transport delivery only, not routing, file validity or preview
success. The receiver reads through disconnect before accepting a line and
rejects incomplete requests, invalid UTF-8, unrecognized verbs, empty or
relative paths, extra delimiters/lines, NUL, embedded CR/LF and oversized input.
It accepts drive-absolute paths, UNC shares and extended filesystem paths, not
Win32 device namespaces. Paths are kept verbatim, compared using the existing
ordinal-ignore-case session path comparison and are not opened by the reader.

The receiver admits one connection and at most one UI-dispatch callback at a
time, with a fixed 131073-byte buffer (one overflow sentinel byte) and a
2-second total read deadline after connection. It waits for dispatcher
admission, not for preview completion. Disconnect, invalid input and read
expiry do not generate a preview. Shutdown cancels the listener, pending read
and dispatch admission before stopping the preview services. The pipe is
independent of the App/host trust and HANDLE-transfer boundaries; the normal
App preview workflow opens the authoritative input and keeps the existing
bounded supervised path.

The window pool is still limited to three slots (ADR-0006). External open and
switch use distinct navigation sources and remain non-activating so the
sending file manager retains selection/keyboard focus. Pending and visible
external unpinned previews are eligible. Toggle closes a matching external
unpinned path, otherwise switches a live external unpinned slot or opens an
unused slot if capacity allows. Switch changes only an existing external
unpinned slot, and is a no-op when the current path matches. Neither action
changes a pinned or Explorer-owned preview. Explorer open/selection/close/zoom
routing excludes external slots; local window commands and pinning remain
available. In-window navigation retains source ownership until close; pinning
or closing invalidates queued input, and existing preview generations reject
stale work. The optional focus-loss rule applies after an external window has
actually acquired and lost focus, not merely when shown passively.

## Verification

- ExternalPreviewProtocolTests cover framing, limits, strict UTF-8, the
  SID/session pipe name, fragmented real local pipe requests, bad clients,
  timeout and shutdown.
- ExternalPreviewRoutingTests cover pending-path toggle, source and pin
  isolation, capacity, ownership across navigation/close, focus and stale
  generations; the existing window and host suites remain applicable.
- `tools/test-preview-window-focus.ps1` guards source-specific routing and
  lifecycle admission. Desktop checks still need to confirm actual focus,
  tray launch, and selection-following with the external client.
