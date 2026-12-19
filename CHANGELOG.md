# Changelog

All notable changes to this SDK. Format: [Keep a Changelog](https://keepachangelog.com/en/1.1.0/); versions follow [semver](https://semver.org/) (see STABILITY.md).

## [Unreleased]

### Added

- `BivrothaOptions.AppId` (the `appId` field on `BivrothaBehaviour`, default `Application.identifier`). Every request to the edge carries it as `X-Bivrotha-App`, so a public source that lists app ids accepts the app (EV-70). New `IHeaderTransport` and `IHeaderFetcher` interfaces carry it; the UnityWebRequest adapters implement them, custom ones that do not send no header.

### Changed

- A secret key (`bvk_`) or management token (`bvpat_`) passed as the property key throws `BivrothaException` with code `secret_key_in_client`; a key that does not start with `bvp_` logs one warning, `propertyKey should start with bvp_`. The key is never printed. Docs and examples spell the keys `bvp_...` (public), `bvk_...` (secret) and `bvpat_...` (management).
- Feature-key examples use `features(["affinity:*", "intent"])` and a result like `{ "affinity:commerce.fashion": 0.7, intent: 2 }` instead of `interest.*`, which the edge never served. Glob rule: `*` matches any run of characters, including `/`, `.` and `:`.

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
