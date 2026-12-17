# Molly transport

All exchanges use `POST /api/molly`, with `application/octet-stream` bodies, over HTTPS. The only other endpoint is
`GET /api/molly/discovery-key`, for the initial discovery (see "Discovering a transport key").
Logins additionally require Android key attestation, see [Attestation/README.md](Attestation/README.md).
New devices are set up with a setup code and register with a single-use token, see [Provisioning/README.md](Provisioning/README.md).
Protected file sharing (`share-*` actions) is specified in [Sharing/README.md](Sharing/README.md), its design in [Sharing/Design.md](Sharing/Design.md).
Encrypted request bodies may be up to 256 KiB.

## Dashboard login links

`dashboard-login` takes `data: {"id":"<session token>"}` with the envelope's session `proof` (see "Session proofs"). A current,
unlocked device session receives
`status: "ok"` and the absolute dashboard URL in `data.url`. Only if an admin enabled **Allow dashboard login** for
that device in the dashboard's expanded actions does the URL carry a `login` query parameter. The opt-in defaults
to off and cannot be changed by shared-password or client-link viewers. Invalid sessions and blocking commands
follow the usual API rules.

The `login` query is opaque and grants the same non-admin dashboard access as the shared password, including
access to all devices. It expires after 30 seconds and is sealed under a per-process key, so a restart also
invalidates it. Opting out, locking, wiping, or deleting the issuing device prevents unopened links from being
used. Opening a valid link removes the query from browser history and logs that dashboard circuit in; an
already-open dashboard stays logged in. Clients must authenticate the API response and check the URL against
their provisioned server origin before opening it. Treat a URL with a `login` query as a credential; do not
store or share it.

## Session proofs

Devices keep their session token (`id`) in the clear, so a locked device can keep sending `ping` and `alert`.
Actions only an unlocked app may take also carry the request envelope's `proof` (next to `nonce` and `timestamp`;
the session `id` stays in `data`): `dashboard-login`, `registration-token`, `associate`, every `share-*` action, and
the passphrase-change `login` that sends an `id` (Attestation/README.md). Other requests omit it.

After a login's secret has unlocked the local data, the client derives the session's proof key and keeps it in
memory only, discarding it when the app locks. The key is never sent; the server derives it again from the entry's
stored secret:

```text
proofKey = CombinedHKDF(IKM=serverHmac, salt=UTF8(id), info=UTF8("MihuBot.Molly.SessionProofKey"), L=64)
proof    = base64(HMAC-SHA512(proofKey, transcript))
```

`CombinedHKDF` is defined [below](#combined-hkdf). `serverHmac` is the raw secret from that login's response, and `id` is the exact session token string. The transcript
encodes each field as `BE32(length) || bytes`, in this order: `UTF8("MihuBot.Molly.SessionProof")`, the version byte
`01`, `UTF8(action)`, the exchange's unmasked 1616-byte transport header (see "Wire format and derivation"), the
decoded 16-byte JSON request nonce, the JSON request `timestamp` as `BE64` Unix seconds, and `UTF8(id)`. `proof` is
standard padded base64 of the 64-byte MAC. Every exchange, including retries, needs a new proof.

A missing or wrong proof is answered like an invalid session (`invalid`) without recording a check-in or activating
the session. A pending lock or wipe is still returned as the `command`, with or without a proof. The key changes with
every login. Test vector: `serverHmac` bytes `00..3F`, `id` `"session-id"`, action `dashboard-login`, header `11` × 16
followed by `22` × 1600, nonce `00..0F` and timestamp `1767225600` give
`proofKey = D8CE066AF9707F69C6EDD1CF7E2DE9C79051757B66585F175B3DC6C138BE080455CF12CB5D7DFDA459EC4F6EEBE54F3C252BBD75A944E238B42CF0FE15AE8956` and
`proof = x8WWY4pqWtMUObFK4H3Bii8XEs6vsMGvOUUWqTp4tdzs7nfGXSc1tfQJxJldRGYgHxxU5DDNAmZpS9M38TauSA==`.

Responses apply a best-effort timing floor randomly selected per request from 10 ms (inclusive) to 20 ms (exclusive) after rate limiting and reading the request body, including decryption failures and subsequent server errors.
Rate limiting and body reading do not count toward the floor; rejections or errors during those steps are not delayed.
Processing time counts toward this floor; slower requests incur no additional delay, and disconnecting does not cancel the wait.
This reduces timing differences for fast paths, but does not make request processing constant-time.

## Discovering a transport key

Every server key is a hybrid public key bundle (see "Wire format and derivation"). The server has a static identity
bundle, used **only for discovery**, and the client pins the SHA-512 digest of it (`digest`, 64 bytes) along with the
bundle itself once it has it.

A setup code only carries the digest (Provisioning/README.md). To get the bundle, request
`GET /api/molly/discovery-key?id=<keyId>`, where `keyId` is the unpadded base64url of the bundle's 16-byte recipient key
ID, `digest[0..16]`. The server answers `404` unless that is one of its current identities, otherwise `200` with
`application/octet-stream` bytes:

```text
CascadeAead(IKM=digest, context=UTF8("MihuBot.Molly.DiscoveryBundle.v1")).Encrypt(bundle)
```

Decrypt it with the [cascade AEAD](#cascade-aead) and require `SHA-512(bundle) == digest`. Only holders of the full
digest can read the bundle, although the key ID itself isn't secret (every request header carries it). This endpoint is
rate limited like the API and is only needed for the initial provisioning; afterwards the client follows rotations
through `discoveryBundle` updates. A `404` means the setup code's identity has been retired: get a new setup code.

Seal `{"action":"transport-key","timestamp":<Unix seconds>,"nonce":"<base64 of 16 random bytes>","data":null}` to the pinned bundle using the envelope below.
Do not include device identifiers, credentials or other application data in discovery.

Decrypt and authenticate the response with the exchange's response key.
A successful response has `status: "ok"` and a `data` object containing:

| Field | Encoding / meaning |
| --- | --- |
| `publicKey` | Standard padded base64 of the rotating key's 1600-byte public key bundle |
| `expiresAt` | Unix seconds; stop using this key before this time |
| `discoveryBundle` | Standard padded base64 of the latest static identity bundle; omitted when the client already pins it |

The pinned-key exchange authenticates this descriptor; it has no standalone signature and must not be accepted from an unauthenticated JSON response.
Validate every bundle (length and the ML-KEM encapsulation key check of FIPS 203),
and use the authenticated `expiresAt` rather than assuming a fixed key lifetime.
Cache the descriptor and replace it with authenticated updates from application responses as described below.
If it approaches expiry without an update, refresh through discovery, allowing for clock skew and request latency.
Seal application requests to the advertised public key.

The server knows which bundle the client pins: the one discovery is sealed to, and the `discoveryKeyId` of application
requests (see "Plaintext framing"). It only includes `discoveryBundle` when that isn't the latest one.
When a descriptor carries it, store it and its SHA-512 digest as the pin for future discovery; without it, keep the current pin.
Never use it for application requests. The server generates a new identity every 30 days (or when an admin rotates it) and
keeps a replaced one for 30 days after its successor was generated, so a client has to see an update within 30 days of a
rotation to keep discovering without a new setup code.

## Wire format and derivation

Every server key, static or rotating, is a hybrid of two key agreements, so exchanges stay confidential as long as
either of them holds, including ML-KEM against a quantum computer:

```text
bundle = x25519PublicKey (32) || mlKemEncapsulationKey (1568)    -- 1600 bytes
```

The ML-KEM key is ML-KEM-1024 (FIPS 203).
Request bytes, with no separators or length prefixes:

```text
(recipientKeyId XOR mac[48..64]) (16) || x25519Ephemeral (32) || mlKemCiphertext (1568) || salt (32) || ciphertext (variable) || mac (64)
```

The header is everything before `salt`, 1616 bytes, unmasked. `recipientKeyId` is the first 16 bytes of SHA-512 of the
recipient's raw bundle (not its base64 text). It selects the server key without transmitting the bundle, for both
discovery and application requests. XOR the first 16 bytes with the last 16 bytes of the MAC after encryption; undo
this before key lookup and key derivation, which uses the unmasked header. Generate a fresh ephemeral X25519
key pair and a fresh ML-KEM encapsulation for every exchange, including retries.
Encrypt the plaintext with the [cascade AEAD](#cascade-aead) derived from `requestKey` (`context = UTF8("MihuBot.Molly.MollyRequestProtector.v3.Request")`), using a fresh random 32-byte salt; `mac` is its 64-byte outer HMAC-SHA512 tag.

Derive 128 bytes with the [combined HKDF](#combined-hkdf):

```text
ssX25519 = X25519(x25519EphemeralPrivateKey, x25519PublicKey)                    -- 32 bytes
ssMlKem  = the ML-KEM-1024 shared secret of mlKemCiphertext                       -- 32 bytes
keys     = CombinedHKDF(IKM=ssX25519 || ssMlKem, salt=header, info=UTF8("MihuBot.Molly.MollyRequestProtector.v3"), L=128)
requestKey  = keys[0..64]
responseKey = keys[64..128]
```

The server decapsulates with the selected private key. It rejects an all-zero X25519 agreement;
ML-KEM rejects implicitly, by producing an unrelated secret, so tampering fails authentication.
The whole header is the key derivation's salt, so altering any of it changes the derived keys and prevents the existing
ciphertext from authenticating.
The responses use the cascade derived from `responseKey` with `context = UTF8("MihuBot.Molly.MollyRequestProtector.v3.Response")`.
The AEAD associated-data input is empty, and the UTF-8 labels have no terminating NUL.

## Combined HKDF

Every key derived from a Diffie-Hellman agreement or another secret goes through `MihuBot/Helpers/Crypto/CombinedHkdf.cs`,
two RFC 5869 HKDFs over structurally unrelated hashes, both over the whole input:

```text
CombinedHKDF(IKM=ikm, salt, info, L) = HKDF-SHA512(IKM=ikm, salt, info, L) XOR HKDF-SHA3-512(IKM=ikm, salt, info, L)  -- ikm is at least 32 bytes, L at most 1024
```

The output is pseudorandom as long as either HMAC is a PRF. An empty salt is HashLen zero bytes for each hash. The `combinedHkdf` entries of
`MihuBot.Tests/Molly/FileSharingVectors.json` are known-answer vectors.

## Cascade AEAD

Every symmetric encryption between client and server (transport requests and responses, file sharing `Enc`) uses
this cascade of two AEAD layers under an outer HMAC-SHA512, `MihuBot/Helpers/Crypto/CascadeAead.cs`. Its output is
`salt (32) || ciphertext || mac (64)`, 128 bytes longer than the plaintext: the ciphertext hides the inner 16-byte tag.

```text
combined = CombinedHKDF(IKM=ikm, salt=kdfSalt, info="MihuBot.CascadeAead.v1.Split" || context, L=192)
macKey   = combined[128 .. 192]

for layer i = 0 .. 1, innermost first:
  key || nonce = HKDF-H_i(IKM=combined[64 i .. 64 i + 64], salt=salt, info="MihuBot.CascadeAead.v1", L=32 + nonceLength_i)
  m_(i+1)      = Layer_i(key, nonce, m_i, aad=associatedData)
mac     = HMAC-SHA512(macKey, BE64(len(associatedData)) || associatedData || salt || m_2)
message = salt || m_2 || mac, with m_0 = plaintext
```

| i | Layer_i | Output | nonceLength_i | H_i |
| --- | --- | --- | --- | --- |
| 0 | AES-256-GCM | ciphertext, then a 16-byte tag | 12 | SHA-512 |
| 1 | XChaCha20-Poly1305 | ciphertext, then a 16-byte tag | 24 | SHA3-512 |

Both layers authenticate `associatedData`. Neither uses secret-indexed tables: AES-GCM, SHA-512 and SHA3-512 come from
the platform, and ChaCha20 and Poly1305 are constant-time by design.

`ikm`, `kdfSalt` and `context` are `CascadeAead.DeriveFrom`'s arguments: the input key material is never used as a
key directly, and each use passes its own `context` rather than deriving a subkey first. `kdfSalt` is empty for
every current use.

Decryption first checks `mac` in constant time, then peels the layers off outermost first, and fails unless the MAC and both layers authenticate. HKDF is RFC 5869
with HMAC over `H_i`; the labels are ASCII without a terminator. The `cascade` entries of
`MihuBot.Tests/Molly/FileSharingVectors.json` are known-answer vectors.

## Plaintext framing

Both requests and responses, including discovery, encrypt the following plaintext:

```text
paddingLength (BE16) || randomPadding (paddingLength bytes) || data (remaining bytes)
```

`paddingLength` is an unsigned 16-bit big-endian count of padding bytes, excluding the two-byte length field and the data.
The length field is always present; zero padding is encoded as `00 00`.
After authenticating and decrypting, skip the specified number of padding bytes and interpret the remaining bytes as data.
Reject frames with a missing length field or a padding length larger than the remaining plaintext.
The padding length and padding bytes are encrypted and authenticated along with the data.
Messages of at most 1024 bytes of data are padded to 1024 bytes, `share-*` actions round larger data up to 16 KiB multiples, and every message then gets 0-512 random padding bytes on top (see [Sharing/README.md](Sharing/README.md#padding)).

Encrypt requests with `requestKey`.
The data is a UTF-8 JSON envelope containing `action`, `timestamp` (current Unix seconds), `nonce`, an optional `proof`
(see "Session proofs"), `discoveryKeyId` and `data`. `discoveryKeyId` is standard padded base64 of the pinned bundle's
16-byte recipient key ID (`digest[0..16]`), so key updates only carry a newer bundle. It is required in every application
request and rejected in discovery.
The JSON `nonce` is standard padded base64 of 16 fresh random bytes and is separate from the AEAD salt.
The server checks timestamp freshness and rejects recently used request nonces.
Proofs bound to an exchange (attestation challenges, session proofs and file sharing identity proofs) cover both the
nonce and the `timestamp`, so a nonce the server no longer remembers can't be reused with an older proof. Choose both
before building such a proof, and send the same values in the envelope.

Response bytes are `salt (32) || ciphertext || mac (64)`, encrypted with `responseKey`; the data after removing padding is a UTF-8 JSON `status`/`data` envelope.
The separate directional keys prevent a request ciphertext from authenticating as a response.

When an application request used an older in-memory key, or its `discoveryKeyId` isn't the latest identity's, its
response also contains a top-level `transportKey` object like the discovery descriptor, regardless of the operation's status.
The server selects this update when encrypting the response, including if rotation occurred during the operation.
Authenticate the response before accepting the descriptor, and use its key for subsequent requests.
Responses to requests using the current key and pinning the latest identity omit `transportKey`; discovery still returns its
descriptor in `data`.
Regularly interacting clients can follow these updates without periodically repeating discovery.

## Key lifecycle and recovery

Rotating keys are independently generated, never derived from the static identity key.
The server generates a new key every 30 seconds; each is advertised as valid for 30 minutes.
Keys are retained for one additional minute of retirement grace; clients must still honor `expiresAt`.
Retirement prevents new lookups of a key but allows existing exchanges to finish; it is not a guarantee that key material has been erased from memory.
Transient session-key and plaintext byte buffers are cleared on a best-effort basis; this does not cover every exception path or managed JSON/string copy.
Discovery itself is not forward-secret: later disclosure of the identity private key reveals its public descriptors, not the rotating private keys.
Identities rotate every 30 days, with the previous one kept for another 30 (see "Discovering a transport key").

A server restart can invalidate a cached key before its advertised expiry.
Unknown or retired recipient keys and invalid envelopes return HTTP 400 without executing an operation.
Clients may perform fresh authenticated discovery and retry once with new ephemeral keys, timestamp and nonce; never fall back to using the static key for application requests.
A transport timeout is different: the operation may already have succeeded, so retrying can duplicate it.

## Test vectors

`MihuBot.Tests/Molly/TransportVectors.json` is a complete exchange: an identity's `privateKey`
(`x25519 (32) || mlKemSeed (64)`), its `publicKey` bundle and
`digest`, the ephemeral X25519 private key and unmasked `header` of a request sealed to it, the resulting IKM
(`sharedSecret`), `requestKey` and `responseKey`, and the bundle as served by the discovery endpoint (`encryptedBundle`).
