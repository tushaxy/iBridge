# iBridge Security & Privacy Architecture

## Threat Model & Guarantees
1. **Local-Only Architecture**: No cloud relay, no analytics/telemetry endpoints, no outbound internet connections during discovery, pairing, transfer, compression, or backup.
2. **Transport Confidentiality & Integrity**:
   - All Wi-Fi and USB companion sessions use **TLS 1.3** (`SslProtocols.Tls13` preferred, `Tls12` minimum only if constrained).
   - Unpaired devices cannot invoke any catalog, file, or restore endpoint.
   - Peer identity is bound via SHA-256 of the X.509 `SubjectPublicKeyInfo` (`SPKI`), pinned after explicit 6-digit PIN pairing.
3. **Pairing Hardening**:
   - 6-digit CSPRNG PIN (`RandomNumberGenerator`), 120-second expiration, maximum 5 failed proofs per session, exponential lockout after failures.
   - Pairing proof uses `HKDF-SHA256` + `HMAC-SHA256` bound to both device SPKI fingerprints and nonces, preventing MITM relay without the PIN.
4. **Session Lifecycle**:
   - Authenticated sessions receive a 256-bit HMAC-signed session token with idle expiry (default 30 min) and hard expiry (12h).
5. **Credential Protection**:
   - **Windows**: Long-term private key and pairing secrets protected with Windows DPAPI (`ProtectedData` / `CurrentUser` scope) or Windows CNG Key Storage. Never stored as plaintext in SQLite.
   - **iOS**: Stored in iOS Keychain (`kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly`).
6. **Filesystem & Archive Safety**:
   - **Path Traversal Protection**: All relative paths and archive entries are normalized via `Path.GetFullPath` and verified to stay strictly within the configured destination root (`StartsWith(root + Path.DirectorySeparatorChar)`). Rejects `..`, UNC paths, drive-qualified entries, and NUL bytes.
   - **Zip-Slip & Zip-Bomb Protection**: Archive extraction enforces per-entry and cumulative uncompressed size bounds and validates entry paths before creating directories or files.
   - **Atomic Writes**: Transfers write to `<filename>.ibridge.part` and promote atomically only after full-file SHA-256 verification succeeds.
   - **Source Non-Destruction**: Source files on iPhone are never deleted or overwritten.
