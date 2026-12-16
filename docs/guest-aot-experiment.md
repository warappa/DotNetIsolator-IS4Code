# Experiment: AOT-compiling the guest (Mono on WASI, .NET 10)

**Question:** Can the guest (`DotNetIsolator.WasmApp`) run without Mono's interpreter, and what does it gain?

**Short answer:** Partly. Mono can AOT-compile the guest's *bundled* assemblies to WebAssembly, and the
sandbox works with it (full test suite passes). Code loaded at runtime, which includes all user assemblies and therefore
every lambda passed to `IsolatedRuntime.Invoke`, always stays interpreted: Mono cannot JIT on WebAssembly.
AOT roughly halves calls that do real serialization, but costs a lot of startup time and host memory.
Not adopted; see [Open steps](#open-steps).

Measured on branch `net10-port` at `79bf1d8` (option B: cached closures, refresh skipped when in sync),
.NET SDK 10.0.405, Mono WASI runtime pack 10.0.16, wasi-sdk 25, Wasmtime 44.0.0, Linux x64. Release builds.

## How to build an AOT guest

Changes to `src/DotNetIsolator.WasmApp/DotNetIsolator.WasmApp.csproj`:

```xml
<PropertyGroup>
  <RunAOTCompilation>true</RunAOTCompilation>
  <PublishTrimmed>true</PublishTrimmed>
</PropertyGroup>

<!-- AOT requires the trimmer to run, but nothing may be removed: user code loaded at runtime needs the full BCL -->
<Target Name="KeepAllAssembliesIntact" AfterTargets="PrepareForILLink">
  <ItemGroup>
    <ManagedAssemblyToLink Update="@(ManagedAssemblyToLink)" TrimMode="copy" />
  </ItemGroup>
</Target>

<!-- AOT-compile only the assemblies listed in $(GuestAotAssemblies); all others are bundled and stay interpreted -->
<Target Name="InterpretAllButHotAssemblies" BeforeTargets="_WasmAotCompileApp">
  <ItemGroup>
    <_GuestAotCompiled Include="@(_WasmAssembliesInternal)" Condition="$([System.String]::Copy(';$(GuestAotAssemblies);').Contains(';%(Filename);'))" />
    <_GuestAotInterpret Include="@(_WasmAssembliesInternal)" Exclude="@(_GuestAotCompiled)" />
    <_AOT_InternalForceInterpretAssemblies Include="@(_GuestAotInterpret)" />
  </ItemGroup>
</Target>
```

Build with `dotnet publish src/DotNetIsolator.WasmApp -c Release -p:GuestAotAssemblies="System.Private.CoreLib;MessagePack;DotNetIsolator.WasmApp"`.
The result is `bin/Release/net10.0/wasi-wasm/AppBundle/DotNetIsolator.WasmApp.wasm`. Without the second target,
every bundled assembly is AOT-compiled.

Pitfalls found on the way:

- **AOT only happens on `publish`.** With `dotnet build`, `RunAOTCompilation` has no effect (identical `.wasm`).
- **AOT requires trimming.** `PublishTrimmed=false` fails with `AOT is not supported without IL trimming`.
- **Trimming must not remove anything.** With default trimming, the guest fails at startup inside MessagePack
  (`Invalid generic instantiation … CollectionFormatterBase`). MessagePack builds formatter types by reflection,
  which the trimmer cannot see. `TrimMode=partial` (plus `_TrimmerDefaultAction=copy`) still trimmed the BCL
  (presumably because BCL assemblies are marked `IsTrimmable`; not verified); user code then failed with
  `Could not resolve type … System.Reflection.Assembly … System.Runtime` (removed type forwarders).
  Setting `TrimMode="copy"` per assembly (`KeepAllAssembliesIntact` above) keeps everything intact.
- **`System.Private.CoreLib` must always be AOT-compiled.** Compiling only `MessagePack` and
  `DotNetIsolator.WasmApp` fails to link (`undefined symbol: aot_wrapper_icall_mini_llvmonly_init_vtable_slot`,
  `aot_wrapper_alloc_…`). Mono emits its shared runtime helpers into CoreLib's AOT output, which every other
  AOT-compiled assembly needs.

## Results

Variants (assemblies AOT-compiled):

- **V1:** `System.Private.CoreLib`, `MessagePack`, `DotNetIsolator.WasmApp` (the minimum that builds)
- **V2:** V1 + `System.Linq.Expressions`, `System.Linq`, `System.Collections`, `System.Collections.Concurrent`, `System.Memory`
- **Full:** all 177 bundled assemblies

### Time per call (µs)

| Case | Interpreter | V1 | V2 | Full |
|---|---|---|---|---|
| Lambda without captures | 1.0 | 1.1 | 1.1 | 1.0 |
| `j++` on a captured `int` (refresh skipped) | 7.0 | 6.0 | 5.5–6.0 | 6.0 |
| Captures `int` + `List` (refreshed every call) | 38 | 20.5 | 18 | 19.5 |
| Captures `string` + object | 50 | 25.5 | 21.5 | 23 |
| New closure on every call (copy + finalizer release) | 28 | 17 | 15 | 16 |

### One-time costs

| | Interpreter | V1 | V2 | Full |
|---|---|---|---|---|
| Guest build | ~1 min (`build`) | 7 min | 8.5 min | 17 min |
| `.wasm` size | 25 MB | 57 MB | 63 MB | 115 MB |
| Wasmtime module compile when the host starts (`new IsolatedRuntimeHost()`) | 0.4 s | 4.7 s | 5.9 s | 12.5 s |
| Host process working set | ~340 MB | ~1.6 GB | ~1.9 GB | ~3.6 GB |
| Creating a runtime / first call | 160 / 90 ms | 117 / 78 ms | 100 / 76 ms | 111 / 90 ms |

In all variants, every call returned correct values, and the guest GC heap stayed flat
(≈4.4 MB after 300,000 calls, both with one closure reused and with a new closure per call).
The test suite passed against the full-AOT guest with the same results as the interpreter
(only the 7 known `ThrowsIf…NotFound` failures).

## Conclusions

- **Three assemblies capture almost the whole gain.** V1 is as fast as full AOT; V2 adds another 10–15 %.
- **AOT roughly halves calls that do real serialization work in the guest** (objects, new closures).
  The common cases, a lambda without captures and option B's `j++`, barely change: there is hardly any
  guest code left in them to speed up.
- **User code stays interpreted.** Only assemblies bundled into the guest at build time can be compiled.
  MessagePack's dynamically generated formatters (DynamicMethod / compiled expressions) are interpreted too.
- **The cost is at startup:** even V1 needs ~4.7 s and ~1.6 GB of host memory for Wasmtime to compile the
  module. It is unclear how much of that memory remains after compiling (not investigated).

## Open steps

1. **Store the compiled module.** Wasmtime can serialize compiled machine code and load it later
   (`Module.Serialize` / `Module.Deserialize`). That would remove most of the module compile time at host start,
   for the interpreter build too (0.4 s), and show how much of the host memory is compile-time only.
   Whether AOT is practical depends on this.
2. Only then decide whether to adopt V1, e.g. as an opt-in build of the guest.
