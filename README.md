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

## Context, session id, trace and batches

Every event carries the typed `context` the edge accepts: `surface`, `app` (name, version, build,
namespace, `installSource`), `os`, `device`, `screen` and, once known, `network` and `campaign`.
`BivrothaBehaviour` fills it from `Application` and `SystemInfo`; in plain C# pass
`BivrothaOptions.Context = new BivrothaAppContext { ... }`, call `SetNetworkType("wifi")` and
`SetCampaign(BivrothaClient.Attribution(url))`. Never put personal data in it.

`context.sessionId` is one id for a burst of events and rolls after `BivrothaOptions.SessionTimeout`
(default 30 min) without an event. The property's `sessionTimeoutSeconds` (remote config, read by
`RefreshConfigAsync`) overrides it. `BivrothaOptions.SessionId = () => id` sends your own id instead.

`BivrothaOptions.Traceparent = () => "00-<trace>-<span>-01"` (or `TrackAsync(name, attrs, traceparent)`)
attaches W3C trace context to the event; an invalid value is not sent.

`BivrothaClient.EventIdFrom("orders", "shop-1", "o-1")` returns the same UUIDv5 in every SDK, so a fact
reported twice is one event.

Batches send the fields their events share once, in `defaults`, with one `sentAt` stamped when the
batch is sent (the edge uses it to correct clock skew and keeps each `occurredAt`).

## Screens, deep links, push and flags

```csharp
await BivrothaBehaviour.Screen("Shop");                    // screen_view with `from`
await BivrothaBehaviour.SetPushToken(token, "fcm");        // or "apns"; sent only after consent
BivrothaBehaviour.Client!.SetPersonalization(true);       // flags need the personalization purpose
var v = await BivrothaBehaviour.Variant("shop_layout");    // local evaluation, $exposure once
await BivrothaBehaviour.Client!.GroupAsync("guild-7");     // later events carry $group_id
await BivrothaBehaviour.Client!.RefreshConfigAsync();      // enabled: false stops all tracking
```

Life-cycle events are automatic (`autoLifecycle` on the `BivrothaBehaviour`, default on): `app_installed` /
`app_updated` (from `Application.version`, kept in storage once consent is granted), the cold `app_opened`, a
warm one when the app returns from pause, and `app_backgrounded`. Turn it off to send them yourself. Push
receipts take the notification data your push plugin hands over (a dictionary):

```csharp
await BivrothaBehaviour.PushReceived(data);   // push_received
await BivrothaBehaviour.PushOpened(data);     // push_opened, then app_opened {from: push}
```

Both return false and send nothing for a notification Bivrotha did not send.

Deep links are tracked automatically (`Application.deepLinkActivated` and a cold-start
`Application.absoluteURL`) as `deep_link_opened` with `utm_*` attribution only.

## App Store privacy manifest

The package ships `Runtime/Plugins/iOS/PrivacyInfo.xcprivacy`; Unity 2022.3.12+ copies package
privacy manifests into the Xcode project. It declares `NSPrivacyTracking = false`, the user id and
product interaction data types (linked, analytics/app functionality, not tracking), and no
required-reason APIs. On older Unity versions merge it into your app's manifest by hand.

## Consent lifecycle

- Starts `unknown`: events wait in memory only; nothing touches disk or network.
- `denied`: queued events are dropped.
- `granted`: the queue is persisted (it survives restarts) and sent in batches to `https://edge.bivrotha.com/v1/batch?k=<key>`.
- Leaving `granted`: storage and the anonymous id are purged, and only a `consent.revoke` notice is sent.

## Features, recommendations, profile and preferences

| Call | Edge route | Notes |
|---|---|---|
| `FeaturesAsync(patterns)` | `GET /v1/profiles/{subject}/features` | empty without personalization consent |
| `RecommendationsAsync(body)`, `RecommendAsync(candidateIds)` | `POST /v1/recommend` | needs `Requester` (`UnityWebRequestRequester`) |
| `ProfileAsync(include, keys, explain)` | `GET /v1/profiles/{subject}` | null without personalization consent |
| `Get/Set/ClearPreferencesAsync` | `/v1/profiles/{subject}/preferences` | analytics consent is enough |
| `MessagesAsync(limit)`, `MarkReadAsync(ids)` | `/v1/profiles/{subject}/messages[/read]` | in-app journey messages; analytics consent is enough |
| `MaxAccountsPerDevice` (default 3) | | an account past the cap gets a fresh anonymous id |
| `AppId` (default `Application.identifier`) | | sent as `X-Bivrotha-App` on every request; a public source that lists app ids accepts the app |

## Lookalikes

```csharp
var out1 = await client.LookalikeAsync(new Dictionary<string, object?> { ["localHour"] = 21 });
client.SetVisitorToken(tokenFromYourServer); // rides in X-Bivrotha-Visitor (IHeaderRequester only)
var s = await client.LookalikeScoreAsync("best_customers", new Dictionary<string, object?>
    { ["subject"] = new Dictionary<string, object?> { ["accountId"] = "u_9" } });
```

A public key naming a known player without a valid visitor token throws `BivrothaException` with
`Status == 403` and `Code == "server_only"`. A 429 `quota_exceeded` is a `QuotaExceededException` (never retried) with `Meter`, `Scope` (`plan` or `dev_allowance`), `Limit`, `Used`, `ResetsAt` and `UpgradeUrl`; the queue is kept and nothing is sent until `ResetsAt`. `RecommendationsAsync` takes `candidates` with attributes
and returns the edge's `removed` ({id, reason}) untouched.

## Compatibility and support

- Feature support across every SDK: [SDK support matrix](SUPPORT-MATRIX.md). Every SDK runs the one shared conformance file (`sdk/conformance.json`, `testdata/conformance.json` in this repo): consent gating, batching, retries, UUIDv7 ids, purposes.
- Versioning: semver. Before 1.0 a minor release may change the API and says so in `CHANGELOG.md`; see the [stability promise](STABILITY.md).
- This repository is a read-only mirror of the SDK in the Bivrotha monorepo. Open issues [here](https://github.com/bivrotha-dev/bivrotha-unity/issues/new?template=sdk.yml); changes land upstream and sync automatically.
