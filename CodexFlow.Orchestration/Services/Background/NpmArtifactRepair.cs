// Copyright (c) 2026 iwaitu
// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text.Json;
using CodexFlow.Contracts;
using CodexFlow.Services.ArtifactAudit;

namespace CodexFlow.Services.Background;

internal sealed record NpmArtifactRepair(string Package, string CurrentVersion, string TargetVersion, int LockfileVersion)
{
    internal const string ManifestPath = "package.json";
    internal const string LockfilePath = "package-lock.json";

    internal static ArtifactDependencyRemediation? GetCandidate(ForgeArtifactVerificationReceipt receipt)
    {
        if (receipt is not { FailureCode: "SecurityGateNotPassed", IdentityVerified: true, BuildPassed: true, TestsPassed: true } ||
            receipt.Audit is not { State: ArtifactAuditState.Fail, ReasonCode: ArtifactAuditReasons.VulnerableHigh } ||
            !receipt.Audit.Layers.Any(layer => layer is { Name: "dependencies", State: ArtifactAuditState.Fail }) ||
            !receipt.Audit.Layers.Any(layer => layer is { Name: "secrets", State: ArtifactAuditState.Pass }) ||
            receipt.Audit.Layers.Any(layer => layer.Name != "dependencies" &&
                layer.State is ArtifactAuditState.Fail or ArtifactAuditState.Error or ArtifactAuditState.NeedsReview))
            return null;

        var blockers = receipt.Audit.Remediation.Where(item =>
            !item.BaselineAccepted && item.HighestSeverity is "High" or "Critical").ToArray();
        return blockers is [{ Ecosystem: "npm", Transitive: false, Action: "UpgradeToAtLeast" } target] &&
            target.Projects is [LockfilePath] && IsPackageName(target.Package) &&
            IsCompatiblePatch(target.CurrentVersion, target.MinimumFixedVersion) ? target : null;
    }

    internal static NpmArtifactRepair? Bind(ArtifactDependencyRemediation target, string? manifestJson, string? lockJson)
    {
        if (manifestJson is null || lockJson is null) return null;
        try
        {
            using var manifest = JsonDocument.Parse(manifestJson);
            using var lockfile = JsonDocument.Parse(lockJson);
            var root = manifest.RootElement;
            var original = lockfile.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.TryGetProperty("workspaces", out _) ||
                root.TryGetProperty("overrides", out _) || Property(original, "lockfileVersion") is not { ValueKind: JsonValueKind.Number } format ||
                !format.TryGetInt32(out var version) || version is not (2 or 3))
                return null;

            var packages = Property(original, "packages");
            var lockedRoot = Property(packages, "");
            var path = "node_modules/" + target.Package;
            var entry = Property(packages, path);
            var declaration = Declaration(root, target.Package);
            if (declaration is null || declaration != Declaration(lockedRoot, target.Package) ||
                Text(entry, "version") != target.CurrentVersion || !UsesPublicRegistry(entry, target.Package, target.CurrentVersion) ||
                !SatisfiesDeclaration(declaration, target.CurrentVersion) ||
                !SatisfiesDeclaration(declaration, target.MinimumFixedVersion!))
                return null;

            return new(target.Package, target.CurrentVersion, target.MinimumFixedVersion!, version);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal bool AcceptsOutput(string originalLock, string updatedLock)
    {
        try
        {
            using var before = JsonDocument.Parse(originalLock);
            using var after = JsonDocument.Parse(updatedLock);
            var oldPackages = Property(before.RootElement, "packages");
            var newPackages = Property(after.RootElement, "packages");
            var path = "node_modules/" + Package;
            var previous = Property(oldPackages, path);
            var target = Property(newPackages, path);
            if (Text(previous, "version") != CurrentVersion || Text(target, "version") != TargetVersion ||
                !UsesPublicRegistry(target, Package, TargetVersion) || !SameExcept(previous, target, "version", "resolved", "integrity") ||
                !SameExcept(oldPackages, newPackages, path) ||
                !SameExcept(before.RootElement, after.RootElement, "packages", "dependencies"))
                return false;

            var oldLegacy = Property(before.RootElement, "dependencies");
            var newLegacy = Property(after.RootElement, "dependencies");
            if (oldLegacy.ValueKind == JsonValueKind.Undefined && newLegacy.ValueKind == JsonValueKind.Undefined)
                return true;
            var legacyTarget = Property(newLegacy, Package);
            return SameExcept(oldLegacy, newLegacy, Package) && Text(legacyTarget, "version") == TargetVersion &&
                UsesPublicRegistry(legacyTarget, Package, TargetVersion) &&
                SameExcept(Property(oldLegacy, Package), legacyTarget, "version", "resolved", "integrity");
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool SameExcept(JsonElement a, JsonElement b, params string[] excluded)
    {
        if (a.ValueKind != JsonValueKind.Object || b.ValueKind != JsonValueKind.Object)
            return false;
        var oldProperties = a.EnumerateObject().Where(p => !excluded.Contains(p.Name, StringComparer.Ordinal)).ToArray();
        var newProperties = b.EnumerateObject().Where(p => !excluded.Contains(p.Name, StringComparer.Ordinal));
        return oldProperties.Length == newProperties.Count() && oldProperties.All(p =>
            b.TryGetProperty(p.Name, out var val) && JsonElement.DeepEquals(p.Value, val));
    }

    private static JsonElement Property(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) ? property : default;

    private static string? Text(JsonElement value, string name) =>
        Property(value, name) is { ValueKind: JsonValueKind.String } p ? p.GetString() : null;

    private static string? Declaration(JsonElement root, string package)
    {
        var dependency = Text(Property(root, "dependencies"), package);
        var development = Text(Property(root, "devDependencies"), package);
        if ((dependency is null) == (development is null) ||
            Property(Property(root, "optionalDependencies"), package).ValueKind != JsonValueKind.Undefined ||
            Property(Property(root, "peerDependencies"), package).ValueKind != JsonValueKind.Undefined)
            return null;
        return dependency ?? development;
    }

    private static bool UsesPublicRegistry(JsonElement entry, string package, string version)
        => Uri.TryCreate(Text(entry, "resolved"), UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
           uri.Host == "registry.npmjs.org" && uri.IsDefaultPort && uri.UserInfo.Length == 0 &&
           uri.Query.Length == 0 && uri.Fragment.Length == 0 &&
           Uri.UnescapeDataString(uri.AbsolutePath) == $"/{package}/-/{package[(package.LastIndexOf('/') + 1)..]}-{version}.tgz" &&
           IsSha512Integrity(Text(entry, "integrity")) &&
           Property(entry, "link").ValueKind == JsonValueKind.Undefined;

    private static bool IsSha512Integrity(string? integrity)
    {
        Span<byte> digest = stackalloc byte[64];
        return integrity is { Length: 95 } && integrity.StartsWith("sha512-", StringComparison.Ordinal) &&
            Convert.TryFromBase64Chars(integrity.AsSpan(7), digest, out var bytes) && bytes == digest.Length;
    }

    private static bool IsCompatiblePatch(string? before, string? after) =>
        TryVersion(before, out var a) && TryVersion(after, out var b) &&
        a.Major == b.Major && a.Minor == b.Minor && b.Build > a.Build;

    private static bool SatisfiesDeclaration(string declaration, string candidate)
    {
        if (declaration.Length < 2 || declaration[0] is not ('^' or '~') ||
            !TryVersion(declaration[1..], out var lower) || !TryVersion(candidate, out var version) ||
            version < lower || version.Major != lower.Major)
            return false;
        if (declaration[0] == '~') return version.Minor == lower.Minor;
        if (lower.Major > 0) return true;
        return version.Minor == lower.Minor && (lower.Minor > 0 || version.Build == lower.Build);
    }

    private static bool TryVersion(string? text, out Version version)
    {
        version = new Version();
        return text?.Split('.') is [var major, var minor, var patch] &&
            Digits(major) && Digits(minor) && Digits(patch) && Version.TryParse(text, out version!);
    }

    private static bool Digits(string digits) =>
        digits.Length is > 0 and <= 9 && (digits.Length == 1 || digits[0] != '0') && digits.All(char.IsAsciiDigit);

    private static bool IsPackageName(string value)
    {
        if (value.Length is 0 or > 120) return false;
        var parts = value[0] == '@' ? value[1..].Split('/') : value.Split('/');
        return parts.Length == (value[0] == '@' ? 2 : 1) && parts.All(part =>
            part.Length > 0 && char.IsAsciiLetterOrDigit(part[0]) &&
            part.All(c => c is >= 'a' and <= 'z' || char.IsAsciiDigit(c) || c is '.' or '_' or '-'));
    }
}
