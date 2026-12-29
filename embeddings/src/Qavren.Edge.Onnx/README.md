# Qavren.Edge.Onnx

ONNX Runtime hosting for the Qavren.Edge suite (sub-project 2): `AddOnnx()`, the session
factory, the execution-provider policy per platform, consent-gated model provisioning with
pinned SHA-256 digests, `UseModelPaths()`, and the resource monitor (`IEdgeResourceMonitor`) the
embedding, ingestion and chat packages pace themselves against.

```
dotnet add package Qavren.Edge.Onnx
```

```csharp
services.AddQavrenEdge(edge => edge
    .AddOnnx());
```

`AddOnnxEmbeddings()` and `AddOnnxChat()` call `AddOnnx()` for you; it is idempotent. Models and
the ORT cache live under the suite's app paths by default. `UseModelPaths(IEdgeModelPaths)`
overrides both locations.

On AOT-only iOS, keep `OnnxOptions.BridgeNativeLogging` at its default of
`false`. ORT 1.30.0 needs runtime code generation to forward native logs
to `ILogger`. ORT uses its own log sink there. The severity, log ID and
Qavren.Edge diagnostics still apply. Other runtimes retain the existing
logging default.

`AddOnnxEmbeddings()` marks its session local-only. Generation, tokenization and ingestion never
start a download. Resolve `IEmbeddingModelProvisioner`, show its `Plan()` (including the licence,
transfer estimate, free space and margin), and call `ProvisionAsync(plan)` only after approval.
`AddOnnxChat()` has its own `IChatModelProvisioner`. Approving one model does not authorize the
other. For a low-level `AddOnnxModel()` registration, set
`OnnxSessionOptions.LocalOnly = true` when first-use resolution must not use a remote source.
In a local-only embedding setup, a custom model source must implement
`ILocalOnnxModelSource` to opt in as trusted local input. Local resolution skips other sources.
Custom stores must implement `IOnnxModelStore.ResolveLocalAsync` for local use. Its default
fails closed. Implement `IOnnxModelProvisioningStore` for explicit planning and approval.
Custom `IEdgeModelPaths` implementations used with the built-in planner must also implement
`IOnnxModelPathPreview` and return the model root without creating it.
Error codes 5000-5299.

Sub-project README: [embeddings/README.md](https://github.com/qavren-oss/qavren-edge/blob/main/embeddings/README.md).
MIT licensed. https://github.com/qavren-oss/qavren-edge
