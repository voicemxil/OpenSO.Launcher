using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OpenSO.Launcher.Models;
using OpenSO.Launcher.Services; // LauncherHandoff — the game→launcher marker written on a successful install
using OpenSO.Launcher.Services.Extraction;

namespace OpenSO.Launcher.Services.Installers;

/// <summary>
/// Port of lib/installers/fso.js — installs the OpenSO client.
/// Steps mirror the upstream:
///   1. Resolve the client package (canonical per-RID manifest first, GitHub release assets as fallback)
///   2. Download it (resilient DownloadService), verifying the manifest's SHA-256 BEFORE extraction
///   3. Create the install directory
///   4. Extract the zip into it
///   5. Register the install (registry on Windows / local config elsewhere)
/// The client is self-contained native .NET, so there's no separate runtime/MacExtras step.
/// </summary>
public sealed class FsoInstaller : IComponentInstaller
{
    public string Code => "FSO";

    private readonly LauncherConfig _config;
    private readonly Action<string, string>? _registerInstall; // (code, installDir) -> write registry/local entry
    private readonly string? _targetVersion; // the version the game server is running, when known
    private static readonly HttpClient Http = new();

    /// <param name="targetVersion">The version the live server advertises (e.g. <c>v0.4.3</c>), when known.
    /// The full package is then resolved from THAT release's manifest rather than from "latest", so the
    /// installed client matches the server it is about to connect to. Null/blank/not a plain
    /// <c>vX.Y.Z</c> tag means "no target": resolve from the latest release, as before.</param>
    public FsoInstaller(LauncherConfig config, Action<string, string>? registerInstall = null,
        string? targetVersion = null)
    {
        _config = config;
        _registerInstall = registerInstall;
        _targetVersion = IsReleaseTag(targetVersion) ? targetVersion!.Trim() : null;
    }

    /// <summary>True for a plain release tag, <c>vMAJOR.MINOR.PATCH</c>. The target version comes from the
    /// server's status response and is spliced into a download URL, so anything else is ignored.</summary>
    internal static bool IsReleaseTag(string? version) =>
        version != null && System.Text.RegularExpressions.Regex.IsMatch(version.Trim(), @"^v\d{1,6}\.\d{1,6}\.\d{1,6}$");

    public async Task InstallAsync(string installPath, IProgress<ProgressReport> progress, CancellationToken ct = default)
    {
        // Pre-flight: the install peaks at zip (temp) + staged extract + old-install backup coexisting.
        // Fail up front with a clear message instead of a cryptic mid-extract I/O error on a full disk.
        DiskSpace.EnsureFreeSpace(installPath, MinFreeBytes, "install the OpenSO client");
        DiskSpace.EnsureFreeSpace(Path.GetTempPath(), MinFreeBytes, "install the OpenSO client");

        // A reinstall/update swaps the whole install dir aside; if the game is running from it the swap
        // fails on Windows (locked dir) and leaves a confusing error. Refuse up front with a clear one.
        if (Directory.Exists(installPath) && GameProcessGuard.IsGameRunning(installPath))
            throw new InvalidOperationException("OpenSO is still running — close the game before reinstalling/updating it.");

        // Step 1: resolve the client package (URL + optional SHA-256) for THIS exact platform.
        progress.Report(new ProgressReport("client", 0, "Locating the latest client…"));
        var package = await ResolveClientPackageAsync(ct)
            ?? throw new InvalidOperationException("Could not obtain OpenSO client release information.");
        RemoteUrl.RequireHttps(package.Url, "the OpenSO client");

        // Step 2: download. When the package came from the manifest it carries a SHA-256; DownloadService
        // verifies it and DELETES the file on mismatch, so a tampered/corrupt package can never reach the
        // extract below (hash-verify precedes extraction). The GitHub fallback carries GitHub's release-asset
        // digest when the feed supplies one (else null) — see ResolveClientPackageAsync for why that path
        // stays exact-RID-only.
        var stamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var tempDir = TempFiles.NewDir("client");
        var tempZip = Path.Combine(tempDir, "client.zip");
        var dl = new DownloadService(package.Url, tempZip, expectedSha256: package.Sha256);
        await dl.RunAsync(ProgressScaler.Scale(progress, "client", 0.00, 0.70), ct); // downloads = first 70%

        // ATOMIC UPDATE. Never extract directly into the live install dir: an interrupted extract (network
        // drop, I/O error, cancellation, crash) would leave it half-gutted with the self-contained .NET
        // runtime files deleted and no way back — an unlaunchable client ("install .NET Desktop Runtime").
        // Instead: extract into a sibling STAGING dir, verify it's a complete client, then swap it into
        // place (moving the old install aside as a BACKUP first, restoring it if the swap fails). Staging
        // and backup are siblings of installPath so the moves are same-volume atomic renames.
        var name = Path.GetFileName(installPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var parent = Directory.GetParent(installPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))?.FullName
                     ?? Path.GetTempPath();
        var staging = Path.Combine(parent, $".{name}.staging-{stamp}");
        var backup = Path.Combine(parent, $".{name}.backup-{stamp}");

        try
        {
            // Step 3 + 4: extract into STAGING. Preserve unix permissions so the native macOS/Linux apphost
            // (and OpenSO.app's executable) keep their +x bit — otherwise the game can't launch.
            TryDeleteDir(staging);
            await ZipExtractor.ExtractAsync(tempZip, staging,
                ProgressScaler.Scale(progress, "client", 0.70, 0.90, "Extracting client files… "), preservePermissions: true, ct);

            // Step 4b: verify the staged client is COMPLETE before we touch the live install. This is the
            // guard against shipping/keeping a truncated extract (the exact failure that gutted the runtime).
            progress.Report(new ProgressReport("client", 0.91, "Verifying client files…"));
            VerifyClientInstall(staging);

            // Step 4c: atomic swap (old -> backup, staging -> live; restore backup on failure).
            progress.Report(new ProgressReport("client", 0.94, "Finalizing update…"));
            bool hadPrevious = Directory.Exists(installPath);
            SwapIntoPlace(staging, installPath, backup);

            // Step 4d: the in-game patcher (update.exe) EXTRACTS a release over the existing install,
            // so anything the release doesn't ship survives an update — saves, the remesh pack, the
            // mesh cache — and the user's Content/config.ini is never overwritten. The swap above
            // replaced the whole folder, so restore those from the old install (now the backup) to
            // land on the same end state the patcher would have produced.
            if (hadPrevious)
            {
                progress.Report(new ProgressReport("client", 0.95, "Restoring user data…"));
                CarryOverUserData(backup, installPath);
            }

            // Step 5: register the install.
            progress.Report(new ProgressReport("client", 0.97, "Registering install…"));
            _registerInstall?.Invoke(Code, installPath);

            // Game→launcher handoff: (re)write the marker so the client can find this launcher on a
            // future version mismatch (see LauncherHandoff). Best-effort; never affects install success.
            LauncherHandoff.WriteMarker(installPath);

            progress.Report(new ProgressReport("client", 1.0, "Installation finished."));
        }
        catch
        {
            // Live install is either untouched (failure before swap) or already restored (failure during
            // swap). Only the staging dir may remain — drop it. The backup is cleaned up in finally.
            TryDeleteDir(staging);
            throw;
        }
        finally
        {
            TryDeleteDir(tempDir); // the downloaded zip + its temp dir (fso.js end() -> dl.cleanup())
            TryDeleteDir(backup);  // on success this is the old install; on a restored failure it's already gone
        }
    }

    /// <summary>
    /// Throws if <paramref name="dir"/> doesn't look like a complete self-contained OpenSO client — a
    /// truncated extract is exactly what deleted the bundled .NET runtime and left an unlaunchable install.
    /// Checks a sane minimum file count plus the presence of the managed entry, the bundled runtime host,
    /// and the apphost. Two valid layouts: the flat win/linux one (code at the install root), and the
    /// macOS CODE-ONLY bundle (apphost + runtime + managed DLLs inside OpenSO.app/Contents/MacOS, with
    /// only Content/ and version.txt at the root — see the client's CreateMacAppBundle target).
    /// </summary>
    internal static void VerifyClientInstall(string dir)
    {
        int fileCount = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Count();
        const int minFiles = 80; // a complete self-contained .NET client is ~200 files; far fewer = truncated
        if (fileCount < minFiles)
            throw new IOException($"Client extract looks incomplete ({fileCount} files, expected >= {minFiles}); refusing to install a broken client.");

        var macCode = Path.Combine("OpenSO.app", "Contents", "MacOS");
        bool Has(string n) => File.Exists(Path.Combine(dir, n)) || File.Exists(Path.Combine(dir, macCode, n));
        if (!Has("OpenSO.dll"))
            throw new IOException("Client extract is missing OpenSO.dll (managed entry) — incomplete download.");
        if (!(Has("hostfxr.dll") || Has("libhostfxr.so") || Has("libhostfxr.dylib")
              || Has("coreclr.dll") || Has("libcoreclr.so") || Has("libcoreclr.dylib")))
            throw new IOException("Client extract is missing the bundled .NET runtime (hostfxr/coreclr) — incomplete download.");
        if (!(Has("OpenSO.exe") || Has("OpenSO")))
            throw new IOException("Client extract is missing the OpenSO apphost — incomplete download.");
    }

    /// <summary>
    /// Atomically replaces the install at <paramref name="installPath"/> with the verified <paramref name="staging"/>
    /// dir: moves any existing install aside to <paramref name="backup"/> first, then moves staging into place.
    /// If the final move fails, the old install is restored from backup. Same-volume Directory.Move is an
    /// atomic rename, so the live path is never in a half-written state.
    /// </summary>
    internal static void SwapIntoPlace(string staging, string installPath, string backup)
    {
        bool hadOld = Directory.Exists(installPath);
        if (hadOld) Directory.Move(installPath, backup);
        try
        {
            Directory.Move(staging, installPath);
        }
        catch
        {
            // Restore the previous install so a swap failure never leaves the user with nothing.
            if (hadOld && !Directory.Exists(installPath) && Directory.Exists(backup))
                Directory.Move(backup, installPath);
            throw;
        }
    }

    /// <summary>
    /// Restores user-owned files from the pre-update install (<paramref name="oldInstall"/>) into the
    /// freshly-swapped <paramref name="newInstall"/>, mirroring the in-game patcher's semantics: files
    /// the new release doesn't ship are kept (saves, remesh .fsom meshes, mesh cache), the user's
    /// Content/config.ini and NLog.config are kept over the shipped defaults (the patcher's
    /// IgnoreFiles), and stray files directly in Content/Patch are dropped like a clean full-zip patch
    /// does (subfolders, e.g. translations, are kept). Code and patcher state are never carried over.
    /// Best-effort per file — a single unrestorable file must not fail the install.
    /// </summary>
    internal static void CarryOverUserData(string oldInstall, string newInstall)
    {
        if (!Directory.Exists(oldInstall)) return;
        // With the code-only macOS bundle, anything code-like at the OLD root is a legacy flat-layout
        // leftover (bare runtime next to the .app) — resurrecting it would just shadow the bundle.
        bool newIsMacBundle = Directory.Exists(Path.Combine(newInstall, "OpenSO.app"));

        foreach (var src in Directory.EnumerateFiles(oldInstall, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(oldInstall, src).Replace('\\', '/');
            string top = rel.Split('/')[0];

            if (top == "OpenSO.app") continue;                        // code-only bundle stays pristine
            if (top is "PatchFiles" or "updateBackup") continue;      // stale patcher state
            if (top.StartsWith('.')) continue;                        // markers / staging leftovers (.openso-install is rewritten below)
            if (newIsMacBundle && !rel.Contains('/') && IsRootCodeFile(rel)) continue;
            if (rel.StartsWith("Content/Patch/", StringComparison.OrdinalIgnoreCase) &&
                rel.Count(c => c == '/') == 2) continue;              // clean-patch behavior: drop stray top-level patch files

            try
            {
                // The patcher never overwrites these (IgnoreFiles) — keep the USER's copy. Everything
                // else only fills gaps: files the new release ships always win.
                bool keepUserCopy = rel.Equals("Content/config.ini", StringComparison.OrdinalIgnoreCase)
                                 || rel.Equals("NLog.config", StringComparison.OrdinalIgnoreCase);
                var dst = Path.Combine(newInstall, rel);
                if (!keepUserCopy && File.Exists(dst)) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                File.Copy(src, dst, overwrite: true);
            }
            catch { /* best effort */ }
        }
    }

    private static bool IsRootCodeFile(string name)
    {
        if (name is "OpenSO" or "createdump") return true; // extensionless unix apphost/diagnostics
        var ext = Path.GetExtension(name).ToLowerInvariant();
        return ext is ".dll" or ".dylib" or ".so" or ".exe" or ".pdb" or ".json" or ".xml";
    }

    private static void TryDeleteDir(string path) { try { if (Directory.Exists(path)) Directory.Delete(path, true); } catch { } }

    // Peak usage: the ~350 MB client zip (temp) + the ~800 MB staged extract + the old install held
    // as a backup during the swap. 1.5 GB gives that headroom (same pattern as TsoInstaller).
    private const long MinFreeBytes = 1536L * 1024 * 1024;

    /// <summary>A resolved client download: the package URL plus the manifest's SHA-256 when one is known
    /// (or GitHub's release-asset digest for the fallback path; null when neither source supplies a hash).</summary>
    internal readonly record struct ClientPackage(string Url, string? Sha256);

    /// <summary>
    /// Source precedence for the game-client full package (see BUILD_AND_TEST.md → "Client update source
    /// precedence"):
    ///
    ///   1. Canonical per-RID manifest (openso-manifest.json, <see cref="LauncherConfig.ClientManifestUrl"/>).
    ///      Parsed as schemaVersion 1, EXACT-RID lookup, returns the RID's hash-verified `full` package.
    ///   2. GitHub release-asset enumeration — a CONTROLLED FALLBACK used ONLY when the manifest is
    ///      *unavailable* (network failure / not published on this release). Still exact-RID (wave-1
    ///      behavior); it carries no hash.
    ///
    /// A manifest that is *reachable but wrong* (malformed JSON, unknown schemaVersion, or missing this RID)
    /// is a HARD FAIL — it does NOT silently downgrade to the less-verified GitHub path, so a corrupt or
    /// hostile manifest can't route the user around hash verification. Missing RID surfaces as
    /// <see cref="PlatformNotSupportedException"/>; a bad schema/shape as <see cref="InvalidOperationException"/>.
    /// Both are surfaced to the user (MainViewModel → "Install failed: …") and never substitute another
    /// platform's payload.
    ///
    /// Returns null only when NEITHER source is reachable (caller reports a generic "couldn't obtain release info").
    /// </summary>
    internal Task<ClientPackage?> ResolveClientPackageAsync(CancellationToken ct) =>
        ResolveClientPackageAsync(CurrentRid(), ct);

    /// <summary>Testable overload — <paramref name="rid"/> is normally this machine's <see cref="CurrentRid"/>.</summary>
    internal async Task<ClientPackage?> ResolveClientPackageAsync(string rid, CancellationToken ct)
    {
        // 0) When we know which version the server is running, install THAT release, not "latest".
        //    The two differ whenever a release has been published but the server has not deployed it yet
        //    (up to a day, on the nightly timer) or the server is pinned / rolled back. Installing "latest"
        //    in that window gives a client the server rejects as mismatched, and the launcher then offers
        //    the same update again, forever. The per-tag manifest is held to the same strictness as the
        //    latest one (SelectFromManifest throws on a reachable-but-wrong manifest). If that release has
        //    no manifest at all, or it cannot be reached, fall through to the latest-release sources below.
        if (_targetVersion != null
            && Updates.DeltaUpdateEngine.PerTagManifestUrl(_config.ClientManifestUrl, _targetVersion) is { } tagUrl)
        {
            string? tagJson = null;
            try
            {
                using var resp = await GetAsync(tagUrl, ct);
                if (resp.IsSuccessStatusCode)
                    tagJson = await resp.Content.ReadAsStringAsync(ct);
                else
                    Log.Warn($"No client manifest published for {_targetVersion} (HTTP {(int)resp.StatusCode}); using the latest release instead");
            }
            catch (Exception ex) { Log.Warn($"Client manifest lookup for {_targetVersion} failed; using the latest release instead", ex); }

            if (tagJson != null)
                return SelectFromManifest(tagJson, rid);
        }

        // 1) Canonical per-RID manifest. A NETWORK failure (unreachable / non-success) leaves the manifest
        //    "unavailable" → fall through to the GitHub fallback. But once we HAVE the manifest bytes we
        //    commit to them: SelectFromManifest throws on a malformed / unknown-schema / missing-RID
        //    manifest and that error propagates (no fallback), so a tampered manifest can't dodge verification.
        string? manifestJson = null;
        try
        {
            using var resp = await GetAsync(_config.ClientManifestUrl, ct);
            if (resp.IsSuccessStatusCode)
                manifestJson = await resp.Content.ReadAsStringAsync(ct);
        }
        catch (Exception ex) { Log.Warn("Client manifest lookup failed; falling back to the GitHub release feed", ex); }

        if (manifestJson != null)
            return SelectFromManifest(manifestJson, rid);

        // 2) GitHub releases fallback. Materialize the asset list INSIDE the try (so a network/parse
        //    failure returns null → generic error), then select OUTSIDE it (so the clear
        //    "unsupported platform" error below is not swallowed).
        List<(string? name, string? url, string? digest)>? assetList = null;
        try
        {
            using var ghResp = await GetAsync(_config.ClientReleaseFeed, ct);
            ghResp.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await ghResp.Content.ReadAsStringAsync(ct));
            if (doc.RootElement.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                assetList = new List<(string?, string?, string?)>();
                foreach (var asset in assets.EnumerateArray())
                    assetList.Add((asset.TryGetProperty("name", out var n) ? n.GetString() : null,
                                   asset.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null,
                                   asset.TryGetProperty("digest", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null));
            }
        }
        catch (Exception ex)
        {
            // Release feed unreachable/invalid — caller reports a generic error.
            Log.Warn("GitHub client release lookup failed; no client URL resolved", ex);
            return null;
        }

        if (assetList != null)
        {
            var picked = PickFullClientAsset(assetList, rid);
            // Exact-RID full client zip; GitHub's release-asset digest ("sha256:<hex>") rides along when present.
            if (picked.url != null) return new ClientPackage(picked.url, picked.sha256);
            // The release IS reachable but ships no client for THIS platform. Never fall back to another
            // RID's payload — fail clearly so the user sees why (surfaced by MainViewModel as "Install failed: …").
            throw new PlatformNotSupportedException(
                $"This OpenSO release does not include a client download for your platform ({rid}) yet.");
        }

        return null;
    }

    /// <summary>
    /// Selects the exact-RID `full` package from the canonical per-RID manifest (openso-manifest.json).
    /// The manifest and its assets are untrusted transport input, so this is strict:
    ///   - malformed JSON or a non-object root  → <see cref="InvalidOperationException"/> (never fall back),
    ///   - <c>schemaVersion</c> absent or != 1  → <see cref="InvalidOperationException"/> ("update the launcher"),
    ///   - this <paramref name="rid"/> absent from <c>clients</c> → <see cref="PlatformNotSupportedException"/>
    ///     (a missing RID is a clear error — NEVER substitute another platform's build),
    ///   - the RID's <c>full</c> package missing its url/sha256 → <see cref="InvalidOperationException"/>.
    /// On success returns the RID's full <c>url</c> and lowercase-hex <c>sha256</c> (verified before extraction).
    /// </summary>
    internal static ClientPackage SelectFromManifest(string json, string rid)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException ex) { throw new InvalidOperationException("The OpenSO client manifest is malformed and could not be read.", ex); }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException("The OpenSO client manifest is malformed (expected a JSON object).");
            if (!root.TryGetProperty("schemaVersion", out var sv) || sv.ValueKind != JsonValueKind.Number
                || !sv.TryGetInt32(out var schema) || schema != 1)
                throw new InvalidOperationException(
                    "The OpenSO client manifest uses an unsupported schema version; please update the launcher.");
            if (!root.TryGetProperty("clients", out var clients) || clients.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException("The OpenSO client manifest is malformed (no clients map).");

            // EXACT-RID lookup only — a missing RID must never borrow another platform's payload.
            if (!clients.TryGetProperty(rid, out var entry) || entry.ValueKind != JsonValueKind.Object)
                throw new PlatformNotSupportedException(
                    $"This OpenSO release does not include a client download for your platform ({rid}) yet.");

            if (!entry.TryGetProperty("full", out var full) || full.ValueKind != JsonValueKind.Object
                || !full.TryGetProperty("url", out var u) || u.ValueKind != JsonValueKind.String
                || !full.TryGetProperty("sha256", out var h) || h.ValueKind != JsonValueKind.String)
                throw new InvalidOperationException(
                    $"The OpenSO client manifest entry for {rid} is missing its full package (url + sha256).");

            var url = u.GetString();
            var sha = h.GetString();
            if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(sha))
                throw new InvalidOperationException(
                    $"The OpenSO client manifest entry for {rid} is missing its full package (url + sha256).");

            // NOTE: `entry.deltas` (Windows-only, optional) is intentionally NOT consumed HERE — the full
            // package is always sufficient. The launcher's incremental path is the headless, transactional
            // DeltaUpdateEngine (Services/Updates), which consumes these `deltas` in the update flow and
            // falls back to this full package on any failure. See BUILD_AND_TEST.md → "Deltas".
            return new ClientPackage(url, sha.Trim().ToLowerInvariant());
        }
    }

    /// <summary>
    /// Lightweight, best-effort fetch of just the canonical client manifest's top-level <c>version</c>
    /// field — used as a fallback source of "what version does the release currently ship" when the live
    /// status endpoint (<c>/userapi/status</c>) is unreachable, so a manual Refresh's game-update banner
    /// stays truthful even while offline from the status API host (see
    /// <see cref="DeltaUpdateEngine.ShouldFallBackToManifest"/>). Unlike <see cref="ResolveClientPackageAsync(CancellationToken)"/>
    /// (used to gate the actual install/update, which hard-fails on a corrupt manifest so nothing can dodge
    /// hash verification, and also enumerates the GitHub release feed as a controlled fallback), this path
    /// is read-only, single-request, and best-effort: any failure — network, malformed JSON, missing field
    /// — returns null rather than throwing, because a stale banner is a minor UX issue, not a security
    /// concern, and never falls through to the GitHub feed (that's a much heavier ask than a version
    /// string).
    /// </summary>
    internal async Task<string?> FetchManifestVersionAsync(CancellationToken ct = default)
    {
        try
        {
            using var resp = await GetAsync(_config.ClientManifestUrl, ct);
            if (!resp.IsSuccessStatusCode) return null;
            var json = await resp.Content.ReadAsStringAsync(ct);
            return ParseManifestVersion(json);
        }
        catch { return null; } // manifest unavailable — caller (Refresh) leaves its offline-safe state as-is
    }

    /// <summary>Pure parse of a manifest's top-level <c>version</c> field (schemaVersion 1, or the field
    /// absent for forward-compat). Tolerant by design — returns null on malformed JSON, a non-object root,
    /// an unknown schema, or a missing/blank version, rather than throwing (unlike <see cref="SelectFromManifest"/>,
    /// which must hard-fail because it gates an actual install). Callers use this only as a best-effort
    /// fallback signal, never to authorize a download.</summary>
    internal static string? ParseManifestVersion(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (root.TryGetProperty("schemaVersion", out var sv) && sv.ValueKind == JsonValueKind.Number
                && sv.TryGetInt32(out var schema) && schema != 1) return null;
            if (!root.TryGetProperty("version", out var v) || v.ValueKind != JsonValueKind.String) return null;
            var version = v.GetString();
            return string.IsNullOrWhiteSpace(version) ? null : version;
        }
        catch { return null; }
    }

    /// <summary>Back-compat URL-only resolver (drops the hash). Kept for callers/tests that only need the
    /// resolved URL; the install path uses <see cref="ResolveClientPackageAsync(CancellationToken)"/> so it
    /// can hash-verify the download.</summary>
    internal Task<string?> ResolveClientZipUrlAsync(CancellationToken ct) =>
        ResolveClientZipUrlAsync(CurrentRid(), ct);

    /// <summary>Testable overload — <paramref name="rid"/> is normally this machine's <see cref="CurrentRid"/>.</summary>
    internal async Task<string?> ResolveClientZipUrlAsync(string rid, CancellationToken ct) =>
        (await ResolveClientPackageAsync(rid, ct))?.Url;

    /// <summary>
    /// Picks the FULL client zip for <paramref name="rid"/> from a release's assets. A release publishes
    /// several assets whose names contain "client" AND the RID: the full client zip
    /// (OpenSO-client-win-x64.zip), the incremental delta zip (…-win-x64.incremental.zip), and its manifest
    /// (…-win-x64.manifest.json). The delta is only the CHANGED files and the manifest isn't even a zip —
    /// installing either yields a broken, verification-failing client (and an "update again" loop). So match
    /// ONLY a real full ".zip" that is NOT the incremental, for this EXACT RID.
    ///
    /// The match is exact-RID ONLY: there is deliberately NO generic/any-platform fallback. A release that
    /// ships no build for this platform must fail with a clear error (see ResolveClientZipUrlAsync) — never
    /// install e.g. the Windows or x64 client on linux-arm64, which the old "first full client zip" fallback
    /// would have done. Returns null when no exact-RID full client zip is present.
    /// </summary>
    internal static string? PickFullClientAsset(IEnumerable<(string? name, string? url)> assets, string rid)
        => PickFullClientAsset(assets.Select(a => (a.name, a.url, (string?)null)), rid).url;

    internal static (string? url, string? sha256) PickFullClientAsset(IEnumerable<(string? name, string? url, string? digest)> assets, string rid)
    {
        foreach (var (name, url, digest) in assets)
        {
            if (name == null || url == null) continue;
            if (!name.Contains("client", StringComparison.OrdinalIgnoreCase)) continue;
            if (!name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) continue;       // excludes .manifest.json
            if (name.Contains("incremental", StringComparison.OrdinalIgnoreCase)) continue; // excludes the delta zip
            if (name.Contains(rid, StringComparison.OrdinalIgnoreCase)) return (url, digest); // exact platform match
        }
        return (null, null); // no build for this RID — caller reports a clear "platform not supported" error
    }

    /// <summary>
    /// This machine's OpenSO release RID — matches the release asset suffixes
    /// (win-x64, linux-x64, osx-x64, osx-arm64).
    /// </summary>
    internal static string CurrentRid()
    {
        string os = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "win"
            : RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "osx"
            : "linux";
        string arch = RuntimeInformation.OSArchitecture switch
        {
            Architecture.Arm64 => "arm64",
            Architecture.X86 => "x86",
            _ => "x64",
        };
        return $"{os}-{arch}";
    }

    private static Task<HttpResponseMessage> GetAsync(string url, CancellationToken ct)
        => Http.SendAsync(HttpRequests.Get(url), ct);
}
