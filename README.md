# Bivrotha Unity SDK

Consent-first Bivrotha analytics client for Unity games, with an offline disk queue and batched sends.

## Install

In Unity, open Window > Package Manager > + > Add package from git URL:

```
https://github.com/bivrotha-dev/bivrotha-unity.git
```

Or add a release `.tgz` with "Add package from tarball". Requires Unity 2021.3+.

## Usage

Add a `BivrothaBehaviour` to a GameObject in your first scene and set its Property Key. Then:

```csharp
using Bivrotha.Unity;

await BivrothaBehaviour.Track("level_start", new Dictionary<string, object> { ["level"] = 1 });
await BivrothaBehaviour.SetConsent(ConsentStatus.Granted); // from your consent dialog
await BivrothaBehaviour.Identify("account-123");
```

- Consent starts `Unknown`: events wait in memory only; nothing touches disk or network.
- `Denied` drops events.
- `Granted` persists the queue under `Application.persistentDataPath/bivrotha` (it survives restarts) and POSTs batches to `/v1/batch?k=<key>`.
- Revoking consent purges the queue and sends only a `consent.revoke` notice.

The core (`Runtime/Core`) is plain C# with no UnityEngine dependency. Build your own `BivrothaClient` with custom `IStorage` / `ITransport` if you need to. A sample is available under Samples in the Package Manager.

Docs: https://bivrotha.com/docs

This repository is a read-only mirror of the SDK in the Bivrotha monorepo. Open issues here; changes land upstream and sync automatically.
