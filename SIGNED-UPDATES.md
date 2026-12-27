# Offline signed updates

The publisher has not configured a trusted signing identity. This workflow becomes usable once you have the publisher's P-256 public key and its SHA-256 fingerprint from an independent trusted source. The key is a DER SubjectPublicKeyInfo file. Obtain the signed manifest, raw 64-byte P1363 signature and ZIP separately.

Run the script with PowerShell 7 after exiting Vantage. The installed version must include the offline updater in its core assembly. Add `-WhatIf` to inspect the signed manifest without applying it.

```powershell
./Signed-Update.ps1 -Package ./Vantage.zip -Manifest ./release.json -Signature ./release.sig -PublisherKey ./publisher.spki -PublisherKeySha256 <trusted-fingerprint>
```

Use `-Rollback` with a currently valid, publisher-signed older release to restore that version. The updater retains the previously installed application in a sibling backup directory. User data, history, drafts and databases are not restored. A backup is not trusted as a release, so choose a signed rollback package.

The manifest is the UTF-8 JSON serialization of `ReleaseTrust.Manifest`. Its signature covers the exact manifest bytes. The manifest must identify product Vantage, runtime win-x64, a three-part version, the ZIP's size and SHA-256 and an unexpired validity time. The package must contain the required portable application files with executable and DLL product versions matching the manifest.

The script never adds a publisher automatically or fetches packages from a feed. Verify the key fingerprint independently. A key and fingerprint delivered together with an untrusted package cannot establish publisher identity.
