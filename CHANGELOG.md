# Changelog

All notable changes to this SDK. Format: [Keep a Changelog](https://keepachangelog.com/en/1.1.0/); versions follow [semver](https://semver.org/) (see STABILITY.md).

## [Unreleased]

### Removed

- **Breaking:** feature flags and experiments: `Flags` and its types, `DecisionAsync`, `VariantAsync`, `RefreshFlags` and `BivrothaBehaviour.Variant`; `JsonReader` stays. The SDK no longer calls `GET /v1/flags` or sends `$exposure` by itself.

### Migration

- Read flags with your flag service's SDK or OpenFeature, using the account id (else the anonymous id) as the distinct id. `track` still accepts `$exposure`.

## [0.5.0] - 2026-12-22

The deprecation-notice period and the release-candidate week were waived for this pre-1.0 release; see Migration.

### Added

- Identifier helpers (shared vectors, `identifierHelpers`): `Bivrotha.Unity.Identifiers`: `NormalizeEmail`, `NormalizePhone`, `HashIdentifier`, `ScrubPii`.
- Flag rules: the `known` and `unknown` condition operators (MK-20) match like `exists` and `not_exists`; the shared vectors pin them.

- Exposure epoch (AJ-83): `Flag.Epoch` (raised each time an experiment on the flag starts or resumes) is part of the exposure memory's key, so a new epoch sends each `$exposure` again.
- `SizeEntry` and `SetSizesAsync(sizes)` write the `sizes` preference (PF-72, PF-P40): an entry per garment domain and sizing system; unset `System`, `Scale`, `Width` and `Length` are left out.
- App life-cycle events (EV-48): `BivrothaOptions.AutoLifecycle` (default true; the `autoLifecycle` field on `BivrothaBehaviour`). `BivrothaBehaviour` sends `app_installed` on the first start of an install and `app_updated {previous_version, previous_build}` when `Application.version` changed (`TrackInstallOrUpdateAsync()`; the version is kept in storage once consent is granted), then the cold `app_opened`, a warm one on each return from `OnApplicationPause`, and `app_backgrounded` plus a flush.
- `PushReceivedAsync(payload)` reports `push_received` and `PushOpenedAsync(payload, action)` reports `push_opened` then `app_opened {from: push}`, with the message, campaign and journey ids read from the notification data (an `IDictionary`, or one holding it). Also `SetPushSubscribedAsync(bool)` and `TrackPushOpenedAsync(payload)` (as in the other mobile SDKs), and the static `BivrothaBehaviour.SetPushSubscribed`, `PushReceived`, `PushOpened`.
- A 429 `quota_exceeded` is never retried (OP-45): it is a `QuotaExceededException` (a `BivrothaException`, `Retryable` false) exposing `Meter`, `Scope`, `Limit`, `Used`, `ResetsAt` and `UpgradeUrl`. `FlushAsync` keeps the queue, logs one warning and sends nothing until `ResetsAt`. `rate_limited` is still retried.
- `SessionTracker.SpaceEntered`, `SpaceLeft`, `ObjectInspected` and `TryOn` send the spatial events on surface `world`; `TrackAsync` takes a per-event `surface` (MK-87).
- `BivrothaClient.EventIdFrom(namespace, ...parts)`: a deterministic event id (UUIDv5, EV-18) every SDK derives the same way, pinned by the shared `eventIdFrom` vectors.
- Batch-level defaults (EV-20): a batch sends the fields its events share (`purposes`, `consentRef`, and the common keys of `subject`, `context` and `provenance`) once in `defaults`, plus one `sentAt` stamped when the batch is sent, never when queued. `BivrothaClient.ToWireBatch` builds the body; the stored queue keeps the long form, so queues written by older versions send unchanged.
- W3C trace context (DX-107): `BivrothaOptions.Traceparent` (a function called once per event) and a `traceparent` argument on `TrackAsync`; a valid value is sent as the event's top-level `traceparent`, an invalid or throwing one is not sent (`BivrothaClient.ValidTraceparent`).
- Typed app context (EV-21): `BivrothaOptions.Context` (`BivrothaAppContext`) sends `context.surface`, `app` (with `installSource`), `os`, `device` and `screen`; `SetNetworkType` sends `context.network`, `SetCampaign` (deep links, set by `BivrothaBehaviour`) sends `context.campaign`. `BivrothaBehaviour` fills the context from `Application` and `SystemInfo`. No personal data.
- Session id (EV-22): every event carries `context.sessionId`, rolled after `BivrothaOptions.SessionTimeout` (30 min) without an event; the property's `sessionTimeoutSeconds` from the remote config (60 to 86400) overrides it, and `BivrothaOptions.SessionId` hands in the host's own id.
- `BivrothaOptions.AppId` (the `appId` field on `BivrothaBehaviour`, default `Application.identifier`). Every request to the edge carries it as `X-Bivrotha-App`, so a public source that lists app ids accepts the app (EV-70). New `IHeaderTransport` and `IHeaderFetcher` interfaces carry it; the UnityWebRequest adapters implement them, custom ones that do not send no header.

### Changed

- A secret key (`bvk_`) or management token (`bvpat_`) passed as the property key throws `BivrothaException` with code `secret_key_in_client`; a key that does not start with `bvp_` logs one warning, `propertyKey should start with bvp_`. The key is never printed. Docs and examples spell the keys `bvp_...` (public), `bvk_...` (secret) and `bvpat_...` (management).
- Feature-key examples use `features(["affinity:*", "intent"])` and a result like `{ "affinity:commerce.fashion": 0.7, intent: 2 }` instead of `interest.*`, which the edge never served. Glob rule: `*` matches any run of characters, including `/`, `.` and `:`.

### Migration

- Nothing to change for correct keys: a public key (`bvp_...`) is accepted as before. If you pass a secret key (`bvk_`) or management token (`bvpat_`) as the property key, replace it with the public key.
- If you read feature keys by `interest.*`, use `affinity:*` (the edge never served `interest.*`).

## [0.4.0] - 2026-12-18

### Added

- Lookalikes: `lookalike(context, options)` (`POST /v1/lookalike`) and `lookalikeScore(seed)`
  (`POST /v1/lookalike/score`). Answers are aggregates over at least 50 neighbours; see
  docs/lookalikes.md. Scoring a known user (`accountId`/`userId`) needs a server secret key.
- `SetVisitorToken(token)`: sent as `X-Bivrotha-Visitor` on `LookalikeAsync` / `LookalikeScoreAsync`
  when the requester implements the new `IHeaderRequester` (`UnityWebRequestRequester` does).
- `BivrothaException` (an `InvalidOperationException`) with `Status` and `Code`, e.g. 403 `server_only`
  when a public key names a known user without a visitor token.
- `RecommendationsAsync` passes `candidates` through and returns the edge's `removed` as-is
  (dictionaries, untyped); covered by the shared conformance file.

## [0.3.0] - 2026-12-18

### Added

- `FeaturesAsync`, `RecommendationsAsync` / `RecommendAsync`, `ProfileAsync`, preferences (`Get/Set/ClearPreferencesAsync`, via the new `IRequester` and `UnityWebRequestRequester`), and `MaxAccountsPerDevice` (shared-device cap, default 3).

### Added

- Feature flags: `DecisionAsync`, `VariantAsync`, `SetPersonalization` and `Flags.Evaluate`
  (ruleset v2, local evaluation, `$exposure` deduped), pinned by `sdk/flags-v2-vectors.json`.
  Needs `BivrothaOptions.Fetcher` (`UnityWebRequestFetcher` in `BivrothaBehaviour`).
- `ScreenAsync`, `OpenUrlAsync` (utm_* only; `BivrothaBehaviour` hooks
  `Application.deepLinkActivated`), `SetPushTokenAsync`, `AliasAsync`, `GroupAsync`.
- `RefreshConfigAsync()` with the remote kill switch (`enabled: false`).

## [0.2.0] - 2026-12-17

### Added

- `SessionTracker` and `BivrothaBehaviour` session/scene events: `session_start`, `session_end` (foreground duration), `scene_loaded`.
- `Runtime/Plugins/iOS/PrivacyInfo.xcprivacy` App Store privacy manifest.

### Fixed

- Events now carry `purposes: ["PURPOSE_ANALYTICS"]`. Without it the edge rejected every event with `400 invalid_envelope`, and because 4xx is permanent the queue dropped them: 0.1.0 delivered nothing.

## [0.1.0]

First release.
