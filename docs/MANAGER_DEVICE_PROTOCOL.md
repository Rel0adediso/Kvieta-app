# Kvieta manager-device protocol v1

Manager phone enrollment, transfer, and PIN recovery use a dedicated HTTPS page on the Kvieta relay. Both devices need internet access for these operations. The QR fragment contains a per-session AES-256-GCM key and the phone's relay credential. The relay stores only encrypted, bounded requests and responses for the lifetime of the session. Each encrypted message authenticates its session, request ID, and direction. The desktop keeps its separate write credential. PIN recovery codes still work offline.

Phones enrolled through the legacy local browser address must be enrolled again from the Control Center. The new HTTPS origin creates a new manager key and PC confirmation binds enrollment and transfer to the proposed device.

The page is delivered over local HTTP because phones cannot trust an ad-hoc desktop TLS certificate. Its Content Security Policy blocks external resources, and the six-digit comparison code must be checked on both screens to confirm that the intended session was opened. It does not prevent an active local-network man-in-the-middle from replacing HTTP content. The browser identity is stored only in that browser profile. Clearing site data, using private browsing, changing the computer's LAN address, or opening another browser profile loses access to that identity and requires administrator-assisted re-enrollment. Local HTTP cannot provide the hardware-backed, non-exportable key guarantees of a native phone application.

## Common encoding

Signed content is UTF-8. Every variable field is encoded with standard padded Base64 of its UTF-8 bytes, then fields are joined with `.`. Timestamps inside signed content are Unix seconds in invariant decimal form. ECDSA uses P-256, SHA-256 and an ASN.1 DER `(r,s)` signature.

The six-digit comparison code is `UInt32BigEndian(SHA256(signedContent)[0..4]) % 1_000_000`, zero-padded to six digits.

Recovery test vector:

```text
kvieta-manager-recovery-v1.QUJD.ZGV2aWNlLTE=.MTcwMDAwMDEyMw==.QVFJREJBPT0=.cGluLXJlc2V0.WVdKalpBPT0=
```

Comparison code: `660957`.

## Enrollment

The companion page creates a P-256 key with the browser's cryptographic random source, stores it in local browser storage for the fixed Kvieta origin, and posts `ManagerDeviceEnrollmentRequest`. `ProofSignatureBase64` signs:

```text
kvieta-manager-enrollment-v1
  .B64(DeviceId)
  .B64(DeviceName)
  .B64(PublicKeyPem)
  .B64(EnrolledAtUtc Unix seconds)
```

Enrollment requires the current administrator PIN, Windows administrator confirmation, a matching six-digit code, and an enrollment timestamp within ten minutes. An active enrollment cannot be overwritten.

## PIN recovery

The challenge signature covers:

```text
kvieta-manager-recovery-v1
  .B64(ChallengeId)
  .B64(DeviceId)
  .B64(ExpiresAtUtc Unix seconds)
  .B64(NonceBase64)
  .B64(Purpose)
  .B64(PayloadHashBase64)
```

For PIN reset, `Purpose` is `pin-reset`. `PayloadHashBase64` binds the approval to the exact salted administrator credential. Guardian independently verifies the enrolled key, purpose, credential binding, expiry, device identity and persistent replay state before changing protected policy.

## Device transfer

Both the current and replacement device sign:

```text
kvieta-manager-transfer-v1
  .B64(CurrentDeviceId)
  .B64(NewDeviceId)
  .B64(NewDevicePublicKeyHashBase64)
  .B64(ExpiresAtUtc Unix seconds)
  .B64(NonceBase64)
```

The public-key hash is Base64(SHA256(UTF8(PublicKeyPem))). The new phone signs first; the same QR is then opened on the currently enrolled phone for the second signature. Transfers expire within ten minutes. A successful atomic replacement makes the same transfer unusable again because the stored current device changes.
