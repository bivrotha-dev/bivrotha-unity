# Bivrotha Unity SDK

Consent-first Bivrotha client for Unity games: offline disk queue, batched sends, revoke purges. Unity 2021.3+. The core (`Runtime/Core`) is plain C# with no UnityEngine dependency.

## Install

Window > Package Manager > + > Add package from git URL:

```
https://github.com/bivrotha-dev/bivrotha-unity.git
```

Or add a release `.tgz` with "Add package from tarball".

## Known issue in 0.1.0

Events are built without a `purposes` field and the edge rejects them with `400 invalid_envelope` ([K7](https://bivrotha.com/docs/known-issues#k7)). The consent handling below is correct; until a release lists the fix in the changelog, send events through your backend (see the [React Native quickstart](https://bivrotha.com/docs/quickstarts/react-native) for the pattern).

## Usage

Add a `BivrothaBehaviour` to a GameObject in your first scene and set its Property Key. Then:

```csharp
using Bivrotha.Unity;

await BivrothaBehaviour.Track("level_start", new Dictionary<string, object> { ["level"] = 1 });
await BivrothaBehaviour.SetConsent(ConsentStatus.Granted); // from your consent dialog
await BivrothaBehaviour.Identify("account-123");
```

The queue lives under `Application.persistentDataPath/bivrotha`. Build your own `BivrothaClient` with custom `IStorage` / `ITransport` if needed. A sample is under Samples in the Package Manager.

## Consent lifecycle

- Starts `unknown`: events wait in memory only; nothing touches disk or network.
- `denied`: queued events are dropped.
- `granted`: the queue is persisted (it survives restarts) and sent in batches to `https://edge.bivrotha.com/v1/batch?k=<key>`.
- Leaving `granted`: storage and the anonymous id are purged, and only a `consent.revoke` notice is sent.

Feed your consent screen's result (and the platform's tracking-permission result) into `setConsent`. The public `bvp_` key needs no verified domain from a native app.

## Documentation

- [React Native quickstart](https://bivrotha.com/docs/quickstarts/react-native)
- [Purposes and consent](https://bivrotha.com/docs/concepts/purposes)
- [SDK matrix](https://bivrotha.com/docs/sdks)
- [Known issues](https://bivrotha.com/docs/known-issues)
- Changelog: https://bivrotha.com/docs/changelog

## License

Apache-2.0.

This repository is a read-only mirror of the package in the Bivrotha monorepo. Open issues here; changes land upstream and sync automatically.
