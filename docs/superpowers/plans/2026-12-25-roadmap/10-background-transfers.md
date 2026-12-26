# 10 · Optional OS-managed model transfers

**P3 · Device feasibility first.** Let an app request a large, approved model transfer that can survive suspension where the OS supports it. Keep the portable path and startup independent of scheduling. Depends on [01](01-embedding-consent.md).

## 1. Decide whether an adapter is justified

- [ ] Read [the current transfer exclusions](../../../../chat/README.md) and inventory the shared `IOnnxModelStore`, `HttpOnnxModelSource`, `OnnxModelLayout.Paths.cs` and `ChatModelProvisioner`. Benchmark foreground resume under repeated suspension with one embedding and one chat manifest. Record completed bytes, repeated bytes, completion time and user interventions.
- [ ] Prototype one platform at a time in the app. Compare an Android OS-managed downloader or scheduled worker against a background URL session on Apple platforms. Recheck current platform documentation, minimum supported versions, transfer destinations, app relaunch callbacks, network constraints and authentication before choosing an API. Record differences for suspension, process eviction, user force-stop and reboot. Promise only behavior demonstrated on a physical device.
- [ ] Stop after the prototype if the OS mechanism cannot protect private files, enforce the requested network policy or support the required authentication. Document the existing foreground alternative. Write an ADR before adding a supported package.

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
