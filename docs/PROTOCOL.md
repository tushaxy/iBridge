# iBridge Transfer Protocol (`IBP/1`)

## Overview
`IBP/1` is a multiplexed, length-prefixed binary + JSON protocol transported over **TLS 1.3** (Wi-Fi) or **usbmuxd TCP -> TLS 1.3** (USB).

## Transport Security
- **Cipher**: TLS 1.3 (`TLS_AES_256_GCM_SHA384` / `TLS_CHACHA20_POLY1305_SHA256`).
- **Identity**: Each device generates a self-signed P-256 ECDSA certificate valid for 5 years. Identity is bound to the SHA-256 fingerprint of its SubjectPublicKeyInfo (`SPKI`).
- **Pairing Handshake**:
  1. Unpaired Windows client connects via TLS 1.3, captures iOS server leaf SPKI fingerprint `F_ios` and TLS channel binding `tls-server-end-point`.
  2. Client sends `PAIR_INIT` with `client_device_id`, `client_name`, `client_spki_sha256`, and `client_nonce` (32 bytes).
  3. iOS displays a 6-digit PIN (`000000`–`999999`, 120s TTL, max 5 failed attempts before lockout) and computes `K_pair = HKDF-SHA256(ikm: PIN || server_nonce || client_nonce, info: "ibridge-pair-v1")`.
  4. Client sends `PAIR_PROVE` with `HMAC-SHA256(K_pair, "client" || client_spki_sha256 || F_ios)`.
  5. iOS verifies proof, persists `client_spki_sha256` in Keychain, and replies `PAIR_COMPLETE` with `HMAC-SHA256(K_pair, "server" || F_ios || client_spki_sha256)` plus an initial session token.
- **Authenticated Session**:
  - Subsequent connections require mutual TLS verification against pinned `SPKI` fingerprints plus `AUTH_SESSION` issuing an HMAC-signed `session_token` (idle timeout 30 min, max 12h).

## Frame Layout (Big-Endian)

| Offset | Size | Field | Description |
| :--- | :--- | :--- | :--- |
| 0 | 4 | `Magic` | `0x49 0x42 0x52 0x31` (`"IBR1"`) |
| 4 | 1 | `Version` | `0x01` |
| 5 | 1 | `FrameType` | `0x01` ControlReq, `0x02` ControlResp, `0x03` ChunkHeader, `0x04` ChunkPayload, `0x05` ChunkAck, `0x06` Heartbeat, `0x7F` Error |
| 6 | 2 | `Flags` | Bit 0: `0x0001` ZstdCompressed; Bit 1: `0x0002` FinalFrame |
| 8 | 4 | `StreamId` | Unsigned 32-bit stream ID (`0` = control channel) |
| 12 | 4 | `PayloadLength` | Unsigned 32-bit byte length (`<= 16,777,216`) |
| 16 | `N` | `Payload` | UTF-8 JSON (Control/ChunkHeader/Ack/Error) or raw bytes (ChunkPayload) |

## Control Commands (`StreamId = 0`)
- `HELLO`: Negotiate capabilities (`max_chunk_size`, `compression_codecs`, `app_version`).
- `PAIR_INIT` / `PAIR_PROVE` / `PAIR_COMPLETE`
- `AUTH_SESSION`
- `GET_DEVICE_INFO`: Device name, model, iOS version, free/total storage, authorized permissions.
- `LIST_CATEGORIES`: Counts, total bytes, and availability status per category.
- `LIST_ITEMS`: Paginated catalog query (`category`, `cursor`, `limit`, `since_utc`, `search`).
- `START_TRANSFER`: Request file stream (`transfer_id`, `item_id`, `chunk_size`, `resume_from_offset`, `verified_chunks`).
- `CANCEL_TRANSFER`: Abort active stream.
- `RESTORE_PUSH`: Upload user-accessible files back to iBridge app container / Files folder.

## Chunk Transfer Flow (`StreamId > 0`)
1. Sender emits `ChunkHeader` JSON: `{ "transfer_id", "chunk_index", "offset", "length", "chunk_sha256", "file_total_size" }`.
2. Sender emits `ChunkPayload` raw bytes (`length` bytes).
3. Receiver verifies `SHA-256(ChunkPayload) == chunk_sha256`, writes at `offset` in `<dest>.ibridge.part`, persists chunk completion in SQLite, and responds `ChunkAck` JSON: `{ "transfer_id", "chunk_index", "status": "ok" }`.
4. After final chunk, sender transmits `file_sha256` in final `ChunkHeader` (`Flags & 0x0002` or `TRANSFER_COMPLETE`). Receiver verifies full `.part` file SHA-256 before atomic move.
