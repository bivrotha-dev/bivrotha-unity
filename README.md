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
- Every event carries `purposes: ["PURPOSE_ANALYTICS"]` and a UUIDv7 id, as the edge requires.

## Sessions and scenes

`BivrothaBehaviour` emits (each can be switched off in the Inspector):

| Event | When | Attributes |
|---|---|---|
| `session_start` | launch, and on return after more than `sessionTimeoutMinutes` (30) in the background | `session_id`, `cold` |
| `session_end` | before a new session starts, and on quit | `session_id`, `duration_s` (foreground time) |
| `scene_loaded` | every `SceneManager.sceneLoaded` | `scene`, `mode` (`single` / `additive`), `session_id` |

The queue is flushed whenever the app is paused. Outside a MonoBehaviour, drive `SessionTracker`
yourself (`Start`, `Pause`, `Resume`, `Quit`, `SceneLoaded`).

## App Store privacy manifest

The package ships `Runtime/Plugins/iOS/PrivacyInfo.xcprivacy`; Unity 2022.3.12+ copies package
privacy manifests into the Xcode project. It declares `NSPrivacyTracking = false`, the user id and
product interaction data types (linked, analytics/app functionality, not tracking), and no
required-reason APIs. On older Unity versions merge it into your app's manifest by hand.

The core (`Runtime/Core`) is plain C# with no UnityEngine dependency. Build your own `BivrothaClient` with custom `IStorage` / `ITransport` if you need to. A sample is available under Samples in the Package Manager.

Docs: https://bivrotha.com/docs

## Compatibility and support

- Feature support across every SDK: [SDK support matrix](SUPPORT-MATRIX.md). Every mobile SDK passes the same conformance suite (`mobile-conformance.json`: consent gating, batching, retries, UUIDv7 ids, purposes); every server SDK passes `conformance.json`.
- Versioning: semver. Before 1.0 a minor release may change the API and says so in `CHANGELOG.md`; see the [stability promise](STABILITY.md).
- This repository is a read-only mirror of the SDK in the Bivrotha monorepo. Open issues here; changes land upstream and sync automatically.
