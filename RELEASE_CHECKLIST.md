# Mosaica 0.1.0-preview.1 release-readiness checklist

This checklist closes the local release audit. It is evidence-oriented: a
machine-checkable item names its artifact, while a decision that cannot be
verified in the repository is explicitly marked for a user. Completing this
file never authorizes an upload, tag, push, or publication.

## Candidate identity and package topology

- [ ] **Source commit/tree** — `eng/pack-local-release-candidate.ps1` records
  `HEAD` and `HEAD^{tree}` in `release-manifest.json`; a clean worktree must be
  confirmed before a candidate is selected (**manual/user decision**).
- [ ] **Version** — both package entries in `release-manifest.json`
  are `0.1.0-preview.1`. Version, description and license presentation are
  provisional pending release preparation (**evidence: `release-manifest.json`**).
- [ ] **Package set** — exactly two IDs are present, with one
  `.nupkg` and one `.snupkg` pair each: `Mosaica` (13 DLLs) and `Mosaica.Avalonia` (1 DLL)
  (**evidence: `release-manifest.json`; `eng/pack-local-release-candidate.ps1`**).
- [ ] **Dependency closure** — the sole internal edge is `Mosaica.Avalonia`
  → `Mosaica`; build-only dependencies do not leak (**evidence: pack script
  archive audit and package-only consumer**).
- [ ] **Digest manifest** — every pair has an ordinally sorted SHA-256 entry;
  the manifest contains no absolute path, fixture, provider URL, or secret
  (**evidence: `release-manifest.json`**).

## Metadata, symbols, and source provenance

- [ ] **License and README** — MIT license, package README, and preview wording
  are present in every package (**evidence: pack script archive audit**).
- [ ] **Release notes** — every nuspec points to
  `https://github.com/kuga00/Mosaica/blob/<HEAD>/CHANGELOG.md#010-preview1`
  (**evidence: pack script nuspec audit; source: `CHANGELOG.md`**).
- [ ] **Symbols** — each shipped DLL has exactly one matching portable PDB in its `.snupkg`
  (**evidence: pack script symbol audit**).
- [ ] **Source Link** — each portable PDB has a Source Link document map whose
  URLs are commit-addressed to the same `HEAD` (**evidence: pack script PDB
  custom-debug-information audit**).
- [ ] **Signing** — this is an `unsigned-preview` candidate; no certificate is
  generated or used (**evidence: `release-manifest.json`; signing decision is
  **manual/user decision**).

## Runtime and support evidence

The S7b desktop gate checks two independent paths on each existing OS/RID:
the package-only consumer (isolated restore, XAML startup and native Skia)
and the source-only RuntimeHarness (synthetic map rendering and interactions).
Both must pass. Earlier 14-package results below are historical evidence only.

- [ ] **Support matrix** — `platform-support.json` is the source of truth and
  uses only `preview`, `compile-only`, or `not-tested`; generated
  `PLATFORM_SUPPORT.md` matches it (**evidence: platform matrix tests**).
- [ ] **Desktop runtime** — raw results are recorded separately in the ignored
  P8-5c-3 hold manifest: run `34858001857` failed on Windows at the exact
  two-feed restore gate; run `34833692960` failed on Windows/macOS and passed
  Linux, with macOS overlay evidence deferred. That historical Windows-only run
  left macOS/Linux `not-run`; none of these results is promoted to support
  (**evidence: `platform-support.json#verification.desktopEvidence`; ignored
  hold manifest; manual/user decision**).
- [ ] **Local Windows follow-up (2026-10-29)** — the cleaned local package-only
  probe passed its existing gates: generated/restored packages 14/14, exactly
  two isolated local restore feeds, five resolved native asset files, measured
  marker/polyline/polygon pixels 108/262/40, and attribution differences 3496.
  Pan/fractional-zoom state and callback/sequence advancement, cleanup, and
  exit code 0 were recorded. `CameraFrameChangedPixels` remained 0: this does
  not establish camera-dependent visual changes or performance acceptance.
  The run used `8922b1f` plus four uncommitted files; their recorded SHA-256
  values match the changes subsequently saved in `7996b0f`. This was not a
  rerun from a checkout of `7996b0f`. Evidence is local/ignored:
  `artifacts/desktop-probe-clean-20261029/` (`execution.log`, `RESULT.md`,
  `result/desktop-probe-summary.json`, `result/semantic-record.json`). This
  local result does not replace hosted OS evidence, select a candidate, or
  promote support; the historical runs and hold above remain unchanged.
- [ ] **Hosted Windows follow-up (2026-10-29)** — Windows-only run
  `40876423253` succeeded on source commit
  `7996b0f09c1e1ff608b513c60f12ac07532a1f4d`. Hosted logs record 15 focused
  contract tests passed and `desktop probe verified: rid=win-x64 packages=14
  restored=14 external=28 semantic=passed trimming=not-tested
  nativeAot=not-tested`. Both the Windows job and conclusion collector succeeded;
  macOS/Linux were skipped, not verified by this run. The old failed runs above
  remain historical evidence. No individual local pixel counts are attributed
  to this hosted run, and this result does not establish camera-dependent
  visual changes or performance acceptance (**evidence: GitHub Actions
  `release-readiness`, run `40876423253`, Windows job log**).
- [ ] **Candidate native-assets evidence** — the existing release-manifest
  audit still records framework-dependent RID/native inspection as
  **not-tested**; the separate local probe result above does not rewrite that
  candidate evidence (**evidence:
  `release-manifest.json`; P8-5c-2 owner**).
- [ ] **Hosted Windows/Linux follow-up (2026-10-30 JST)** — run `40905448122`
  succeeded for both OSes and the collector on the same source
  `c5089013497e0488e2edb9e4051da3b8ffd22404`, completed
  `2026-10-29T15:54:03Z`. Each OS passed 15 contract tests, generated/restored
  14 packages and passed the existing semantic gates. External packages were
  28 for Windows and 27 for Linux. Linux used Ubuntu x64/Xvfb; this is not
  evidence for all distros, Wayland, manual interaction quality, performance
  acceptance or camera visual changes. macOS was not run and is outside the
  initial Windows + Linux release target. Trimming/NativeAOT remain not-tested
  (**evidence: `release-readiness` run `40905448122`, per-OS job logs**).
- [ ] **Trimming and NativeAOT** — both remain `not-tested` and unsupported
  claims (**evidence: `release-manifest.json`, `README.md`, `PACKAGE_README.md`,
  `PLATFORM_SUPPORT.md`**).
- [ ] **WPF/mobile/browser/Hybrid/Unity/Kitty/CLI** — no broader support is
  inferred from the Windows proof (**evidence: `platform-support.json`; P10
  handoff**).

## Consumer and publication boundaries

- [ ] **Package-only consumer** — restore/build uses only the generated local
  feed plus the evaluated external seed, with no repository `ProjectReference`
  or internal API (**evidence: pack script isolated consumer audit**).
- [ ] **Sample boundary** — sample and test/runtime harnesses remain
  `IsPackable=false` and `IsPublishable=false` (**evidence: project files and
  pack script archive audit**).
- [ ] **Data and attribution ownership** — applications supply style, tile,
  glyph, sprite, and attribution inputs; packages do not embed provider data
  (**evidence: `README.md`, `PACKAGE_README.md`, canonical sample**).
- [ ] **Non-publication** — the audit script performs no NuGet push, GitHub
  release/tag, upload, credential read, or signing operation (**evidence:
  `eng/pack-local-release-candidate.ps1`; source-shape test**).
- [ ] **Package IDs, owner, prefix, NuGet account, 2FA, and API key** — verify
  outside the repository (**manual/user decision**).
- [ ] **Final decision** — P8-5c-3 is a candidate-free `hold`: no candidate digest
  or publish option, package archive, or registry action is present. A
  future reopen requires safe handling of the hosted SDK library-packs source,
  successful Windows runtime evidence, and a separate macOS decision
  (**evidence: ignored P8-5c-3 hold manifest; manual/user decision**).
  These are the recorded hold's reopening conditions, not a claim that the
  new local result automatically satisfies hosted verification, resolves
  macOS policy, or authorizes candidate selection/publication.
  The Windows-only success for `7996b0f` is historical follow-up evidence.
  The newer same-commit Windows/Linux success for `c508901` supplies both
  target OS runtime results. The old reopening conditions above are historical:
  the user now targets Windows + Linux, excluding macOS. Final evidence-commit
  CI, matching documentation/metadata, clean HEAD, candidate audits/generation
  and digests, and explicit publication approval remain. No candidate has been
  selected; the candidate-free hold remains.

## Follow-up ownership

- P8-5c-2 owns the three-OS package-only harness, native runtime probe, and
  matrix workflow.
- P8-5c-3 owns candidate freeze and any digest-based publish/hold decision.
- P10 owns mobile, browser rendering, Unity, WPF productization, Kitty, CLI,
  and trimming/NativeAOT compatibility work.
