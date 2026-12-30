# 10 · Optional OS-managed model transfers

**P3 · Device feasibility first.** Let an app request a large, approved model transfer that can survive suspension where the OS supports it. Keep the portable path and startup independent of scheduling. Depends on [01](01-embedding-consent.md).

## 1. Decide whether an adapter is justified

- [x] Read [the current transfer exclusions](../../../../chat/README.md#foreground-transfer-and-retry) and inventory the shared `IOnnxModelStore`, `HttpOnnxModelSource`, `OnnxModelLayout.Paths.cs` and `ChatModelProvisioner`.
- [x] Measure foreground cancellation and retry on the host with both pinned manifests, using both HTTP 206 and HTTP 200 on resume. Verify the final files and offline reopen.
- [x] Benchmark foreground resume on Android under repeated suspension with one embedding and one chat manifest. Record completed bytes, repeated bytes, completion time and user interventions.
- [x] Verify foreground recovery on the Mac mini simulator after two controlled pauses and, separately, two terminations and explicit retries per model. Check saved lengths, HTTP ranges, digests and offline use.
- [ ] Physical iOS behavior remains unverified. No physical iOS device is available. Keep this separate from the simulator evidence.
- [ ] Prototype one platform at a time in the app. Compare an Android OS-managed downloader or scheduled worker against a background URL session on Apple platforms. Recheck current platform documentation, minimum supported versions, transfer destinations, app relaunch callbacks, network constraints and authentication before choosing an API. Record differences for suspension, process eviction, user force-stop and reboot. Promise only behavior demonstrated on a physical device.
- [ ] Stop after the prototype if the OS mechanism cannot protect private files, enforce the requested network policy or support the required authentication. Document the existing foreground alternative. Write an ADR before adding a supported package.

### Feasibility record, 2026-12-27

**Hold at section 1.** The initial measurements were host-only. See the
[Pixel follow-up](#pixel-follow-up) for the Android evidence. Keep the
existing foreground path. No adapter, scheduler dependency or package has been added.

#### Current behavior

- `EmbeddingModelProvisioner` supplies the approved manifest to the store.
  `ChatModelProvisioner` checks bundle space and calls the application's
  transfer policy before `EnsureAsync`. Its API accepts no approved plan.
  Do not assume it can bind a delayed callback to the earlier approval.
- `OnnxModelStore` serializes by model ID within a store instance. This gate
  cannot coordinate independent processes. `OnnxModelLayout.Paths.cs` uses
  the graph digest prefix for the directory and a sibling `.part` file.
  Two different bundles can share a graph. Match every manifest file.
- `HttpOnnxModelSource` adopts verified completed files and requests the
  remaining range for a partial file. The ETag lives only within the call.
  HTTP 200 replaces a partial file and 416 discards it before retry.
  A full-size partial can finish verification locally. Only after success
  does the store publish `.qavren-model.json`.
- The sample cancels embedding work on page exit. Chat checks for Wi-Fi
  at admission. Its Cancel button only affects generation.
  Neither path binds the actual connection to a network for its lifetime.

#### Host evidence

[Replay procedure and results](../../../site/benchmarks.md#foreground-transfer-replay).
At `f9b1535` plus working tree the replay used MiniLM
`1110a243fdf4706b3f48f1d95db1a4f5529b4d41` and Qwen3
`c1d7bbbbb20630eef24c00d8ad18250bd57b232c`. Two explicit retries completed
each interrupted transfer. The 206 path repeated zero bytes. Ignored ranges
repeated the equivalent of the entire largest file in each bundle.
The amount quoted by `Plan()` therefore cannot enforce a hard data cap.
Elapsed times exclude user delays and network transport.

#### Platform checks before a prototype

These are platform contracts. Device results for every row remain open.

| Candidate | Constraints and remaining checks |
| --- | --- |
| Android [user-initiated data transfer job](https://developer.android.com/develop/background-work/background-tasks/uidt) | API 34+, sample minimum 24. Schedule from visible user action with permission, network constraints and notification. A worker could reuse the existing private store and reacquire authorization. Check the [assigned network](https://developer.android.com/reference/android/app/job/JobParameters#getNetwork()) at execution and on changes. Requested constraints can be relaxed. Task Manager Stop can kill the process without a stop callback. Test eviction, Settings force-stop and reboot separately. |
| Android [DownloadManager](https://developer.android.com/reference/android/app/DownloadManager.Request) and [long-running workers](https://developer.android.com/develop/background-work/background-tasks/persistent/how-to/long-running) | The downloader exposes external destinations and request headers. Neither establishes the required internal staging and credential lifecycle. Long-running workers require the appropriate foreground service type on recent targets and can consume Android 16 job quota. Keep foreground retry below API 34 pending evidence. |
| iOS [background URL session](https://developer.apple.com/documentation/foundation/urlsessionconfiguration/background(withidentifier:)) | Available since iOS 8, sample minimum 15.4. The system can transfer during suspension and reconnect after eviction using the same identifier. User force-quit cancels transfers and prevents automatic relaunch. Test reboot separately. |
| iOS [download delegate](https://developer.apple.com/documentation/foundation/downloading-files-in-the-background) | Move the temporary file into private staging before the callback returns. Restore the session on relaunch and complete the app delegate event handler after delivery. Verify [cellular](https://developer.apple.com/documentation/foundation/urlsessionconfiguration/allowscellularaccess), [expensive](https://developer.apple.com/documentation/foundation/urlsessionconfiguration/allowsexpensivenetworkaccess) and [constrained](https://developer.apple.com/documentation/foundation/urlsessionconfiguration/allowsconstrainednetworkaccess) policies separately. Background redirects are automatic. Require evidence for authenticated redirects, token expiry and private file protection before accepting this path. |

On each device, use a fresh test installation and a controlled endpoint
serving the pinned files. Log the response status, requested range, bytes
actually sent, elapsed time including suspension, explicit approvals and
manual retries. Compare an uninterrupted run with two suspensions near
25% and 75% of the largest file. Record observed offsets even if the OS
lets the transfer continue. Check the final digests, readiness and offline
reopen. Keep URLs, headers, paths and credentials out of reports.

### Pixel follow-up

The [Pixel 10 Pro XL results](../../../site/benchmarks.md#pixel-foreground-transfers)
separate two Home cycles per model from two confirmed process freezes.
Both bundles resumed in the same process. No duplicate bytes, manual
retries or early readiness were observed. Qwen3 took 73,220 ms with
freezes and 64,967 ms uninterrupted. MiniLM took 59,980 and 59,919 ms.

A separate [force-stop test](../../../site/benchmarks.md#force-stop-and-explicit-retry)
used two explicit relaunches per model. All four HTTP 206 offsets and
new plan estimates matched retained files. Server body writes exceeded
bundle sizes by 2,031,616 bytes for MiniLM and 38,846,464 for Qwen3.

Keep foreground retry. Short pauses on this setup did not require a
scheduler. Longer suspension, network constraints, OS eviction and reboot
remain unresolved. No OS-managed job ran.

### iOS simulator follow-up

The [six simulator runs](../../../site/benchmarks.md#ios-simulator-foreground-transfers)
verified both bundles offline. Process pauses needed no retries. After
termination, all four HTTP 206 offsets matched the retained files. Excess
server writes totaled 229,376 bytes for MiniLM and 2,310,144 for Qwen3.
These results leave physical iOS suspension and OS-managed transfers open.

## 2. Define ownership and durable state

- [ ] Keep OS types in optional platform adapters. Start in `foundation/samples/Qavren.Edge.Sample` under the relevant platform folder. Reuse the host lifecycle and progress UI. Treat the [ingestion samples](../../../../ingestion/samples) as examples of application wiring only. Neither core nor ordinary startup should schedule a job.
- [ ] Use an explicit enqueue operation separate from foreground `ProvisionAsync`. Require an approved plan for the exact manifest, revision, expected file digests, transfer size and network policy. Check disk margin and permission before enqueue and again before accepting results. If a plan changes, require a fresh decision.
- [ ] Store an opaque job ID, model and manifest identity, per-file OS task IDs, expected lengths and digests, temporary locations and state in app-private storage. Reacquire credentials through the application. Exclude bearer tokens, signed URLs, model contents and user paths from persistent job descriptions, notifications and logs.
- [ ] Specify transitions from queued to transferring, verifying and ready, with retryable, cancelled and permanently failed outcomes. Use a generation or attempt ID so late callbacks cannot revive a cancelled job. Reconcile a duplicate enqueue, missing OS job, changed revision and partially completed bundle on relaunch. Bound retries and let the user cancel or retry.
- [ ] Coordinate with the model store's per-model gate. Prevent duplicate foreground and background downloads of the same manifest. Download only into private staging. Check paths, every length and SHA-256 digest through the existing verification logic. Publish the ready marker once after the complete bundle verifies. A successful OS callback alone never establishes readiness.

## 3. Integrate without delaying host startup

- [ ] In the sample let the user choose foreground or supported background transfer, see progress, revoke queued work and retry after policy changes. Keep local-only operations available while a job runs. Ensure completion callbacks can reconcile durable state without loading ONNX or waiting for the ordinary UI to start.
- [ ] Use a fake scheduler and a controllable local test server to replay duplicate, reordered and missing callbacks, range refusal, truncated data, expired authorization, digest mismatch, changed manifest, insufficient disk, network denial and cancellation during verification. Exercise the same model through chat and embeddings. Test startup time with pending and failed jobs.
- [ ] If promoted out of the sample, update solution, platform minimums, package inventory, trimming and CI following [12](12-docs-release.md). Document registration, platform permissions, supported OS guarantees and fallback. Keep the adapter absent from a host-only package graph.

## Device release matrix

- [ ] On Android and iOS run a clean install, decline, approve on permitted network, change connectivity, suspend, resume, kill the process, relaunch and interrupt verification. Record the exact OS and hardware, observed job lifecycle, bytes and final digest. Test user termination separately from OS eviction.
- [ ] Confirm no transfer on denial, no ready marker for incomplete files, no duplicate job after relaunch, no automatic retry after cancellation and usable verified files without a second download. Build and release each platform independently.

## Verification

```powershell
dotnet run --project embeddings/tests/Qavren.Edge.Onnx.Tests -c Release -f net10.0 -p:TargetFrameworks=net10.0
dotnet run --project chat/tests/Qavren.Edge.Chat.Tests -c Release -f net10.0 -p:TargetFrameworks=net10.0
```

Run `dotnet build foundation/samples/Qavren.Edge.Sample -c Debug -f net10.0-android` on an Android-capable host. On a Mac with the iOS workload, use `-f net10.0-ios`. Add the adapter's fake-scheduler tests to its owning test project. Host suites and sample compilation alone do not establish background behavior.

[Roadmap and shared checks](README.md)
