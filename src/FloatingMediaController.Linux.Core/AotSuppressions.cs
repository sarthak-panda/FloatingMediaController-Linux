using System.Diagnostics.CodeAnalysis;

// BrowserBridgeServer is vendored from the main repository (Upstream/, never edited here). Its Send(int, object)
// serializes with JsonSerializer.Serialize<object>, which NativeAOT flags. Every payload this app sends is a
// JsonElement built by MainViewModel.Command, whose converter is built into System.Text.Json and needs neither
// reflection over user types nor generated code. The app keeps System.Text.Json's reflection fallback on
// (JsonSerializerIsReflectionEnabledByDefault) so the object-typed call can find that converter; a test checks
// the published binary sends a command (tests/ui/demo.sh drives the bridge).
[assembly: UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode", Scope = "member",
    Target = "M:FloatingMediaController.Services.BrowserBridgeServer.Send(System.Int32,System.Object)",
    Justification = "Payloads are JsonElement values; see above.")]
[assembly: UnconditionalSuppressMessage("AOT", "IL3050:RequiresDynamicCode", Scope = "member",
    Target = "M:FloatingMediaController.Services.BrowserBridgeServer.Send(System.Int32,System.Object)",
    Justification = "Payloads are JsonElement values; see above.")]
