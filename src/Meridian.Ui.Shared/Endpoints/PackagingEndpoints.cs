using Meridian.Identity.Auth;
using System.Text.Json;
using Meridian.Storage.Packaging;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// HTTP API endpoints for the Portable Data Packager.
/// </summary>
public static class PackagingEndpoints
{
    private static readonly JsonSerializerOptions s_jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    /// <summary>
    /// Maps all packaging-related endpoints.
    /// </summary>
    public static void MapPackagingEndpoints(this IEndpointRouteBuilder app, string dataRoot)
    {
        var resolvedDataRoot = Path.GetFullPath(dataRoot);
        var packagesRoot = Path.GetFullPath(Path.Combine(resolvedDataRoot, "..", "packages"));
        var packager = PortableLedgerPackaging.CreatePackager(resolvedDataRoot);

        // ==================== PACKAGE CREATION ====================

        // Create a new portable data package.
        // POST /api/packaging/create
        app.MapPost("/api/packaging/create", async (PackageRequest request, CancellationToken ct) =>
        {
            return await EndpointHelpers.GuardAsync(async () =>
            {
                try
                {
                    var options = new PackageOptions
                    {
                        Name = request.Name ?? $"market-data-{DateTime.UtcNow:yyyyMMdd}",
                        Description = request.Description,
                        OutputDirectory = packagesRoot,
                        Symbols = request.Symbols,
                        EventTypes = request.EventTypes,
                        StartDate = request.StartDate,
                        EndDate = request.EndDate,
                        Format = ParseFormat(request.Format),
                        CompressionLevel = ParseCompression(request.CompressionLevel),
                        IncludeQualityReport = request.IncludeQualityReport ?? true,
                        IncludeDataDictionary = request.IncludeDataDictionary ?? true,
                        IncludeLoaderScripts = request.IncludeLoaderScripts ?? true,
                        VerifyChecksums = request.VerifyChecksums ?? true,
                        Tags = request.Tags,
                        CustomMetadata = request.CustomMetadata
                    };

                    if (!string.IsNullOrWhiteSpace(request.OutputDirectory))
                    {
                        if (!TryResolvePathWithinBase(request.OutputDirectory, packagesRoot, out var resolvedOutputDirectory))
                        {
                            return Results.BadRequest(new { error = "Invalid OutputDirectory: path must stay within the packages root." });
                        }

                        options.OutputDirectory = resolvedOutputDirectory;
                    }

                    var result = await packager.CreatePackageAsync(options, ct);

                    return result.Success
                        ? Results.Json(result, s_jsonOptions)
                        : Results.BadRequest(new { error = result.Error, warnings = result.Warnings });
                }
                catch (OperationCanceledException)
                {
                    return Results.StatusCode(499); // Client Closed Request
                }
            },
            "Package creation failed",
            includeExceptionMessage: true);
        }).RequirePermission(UserPermission.ManageStorage);

        // ==================== PACKAGE IMPORT ====================

        // Import a package into storage.
        // POST /api/packaging/import
        app.MapPost("/api/packaging/import", async (ImportRequest request, CancellationToken ct) =>
        {
            return await EndpointHelpers.GuardAsync(async () =>
            {
                try
                {
                    if (string.IsNullOrWhiteSpace(request.PackagePath))
                    {
                        return Results.BadRequest(new { error = "PackagePath is required" });
                    }

                    if (!TryResolvePathWithinBase(request.PackagePath, packagesRoot, out var packagePath))
                    {
                        return Results.BadRequest(new { error = "Invalid PackagePath: path must stay within the packages root." });
                    }

                    if (!TryResolveImportDestination(request.DestinationDirectory, resolvedDataRoot, out var destination))
                        return Results.BadRequest(new { error = "DestinationDirectory must be the storage root or a directory under imports." });

                    var result = await packager.ImportPackageAsync(
                        packagePath,
                        destination,
                        request.ValidateChecksums ?? true,
                        request.MergeWithExisting ?? false,
                        ct);

                    return result.Success
                        ? Results.Json(result, s_jsonOptions)
                        : Results.BadRequest(new { error = result.Error, validationErrors = result.ValidationErrors });
                }
                catch (OperationCanceledException)
                {
                    return Results.StatusCode(499);
                }
            },
            "Package import failed",
            includeExceptionMessage: true);
        }).RequirePermission(UserPermission.ManageStorage);

        // ==================== PACKAGE VALIDATION ====================

        // Validate a package without extracting.
        // POST /api/packaging/validate
        app.MapPost("/api/packaging/validate", async (ValidateRequest request, CancellationToken ct) =>
        {
            return await EndpointHelpers.GuardAsync(async () =>
            {
                if (string.IsNullOrWhiteSpace(request.PackagePath))
                {
                    return Results.BadRequest(new { error = "PackagePath is required" });
                }

                if (!TryResolvePathWithinBase(request.PackagePath, packagesRoot, out var packagePath))
                {
                    return Results.BadRequest(new { error = "Invalid PackagePath: path must stay within the packages root." });
                }

                var result = await packager.ValidatePackageAsync(packagePath, ct);

                return Results.Json(new
                {
                    isValid = result.IsValid,
                    packagePath,
                    manifest = result.Manifest,
                    issues = result.Issues,
                    missingFiles = result.MissingFiles,
                    error = result.Error
                }, s_jsonOptions);
            },
            "Package validation failed",
            includeExceptionMessage: true);
        }).RequirePermission(UserPermission.ManageStorage);

        // ==================== PACKAGE CONTENTS ====================

        // List contents of a package.
        // GET /api/packaging/contents?path={packagePath}
        app.MapGet("/api/packaging/contents", async (string path, CancellationToken ct) =>
        {
            return await EndpointHelpers.GuardAsync(async () =>
            {
                if (string.IsNullOrWhiteSpace(path))
                {
                    return Results.BadRequest(new { error = "Path query parameter is required" });
                }

                if (!TryResolvePathWithinBase(path, packagesRoot, out var packagePath))
                {
                    return Results.BadRequest(new { error = "Invalid path: path must stay within the packages root." });
                }

                var contents = await packager.ListPackageContentsAsync(packagePath, ct);

                return Results.Json(contents, s_jsonOptions);
            },
            "Failed to read package",
            mapException: ex => ex switch
            {
                FileNotFoundException => Results.NotFound(new { error = $"Package not found: {path}" }),
                InvalidOperationException ioex => Results.BadRequest(new { error = ioex.Message }),
                _ => null
            },
            includeExceptionMessage: true);
        })
        .RequireAnyPermission(UserPermission.ExportData, UserPermission.ManageStorage);

        // ==================== LIST PACKAGES ====================

        // List available packages in the packages directory.
        // GET /api/packaging/list
        app.MapGet("/api/packaging/list", async (string? directory) =>
        {
            return await EndpointHelpers.GuardAsync(async () =>
            {
                var packagesDir = packagesRoot;
                if (!string.IsNullOrWhiteSpace(directory))
                {
                    if (!TryResolvePathWithinBase(directory, packagesRoot, out var resolvedPackagesDirectory))
                    {
                        return Results.BadRequest(new { error = "Invalid directory: path must stay within the packages root." });
                    }

                    packagesDir = resolvedPackagesDirectory;
                }

                if (!Directory.Exists(packagesDir))
                {
                    return Results.Json(new { packages = Array.Empty<object>() }, s_jsonOptions);
                }

                var packages = Directory.GetFiles(packagesDir, "*.zip")
                    .Concat(Directory.GetFiles(packagesDir, "*.tar.gz"))
                    .Concat(Directory.GetFiles(packagesDir, "*.7z"))
                    .Select(p => new
                    {
                        path = p,
                        fileName = Path.GetFileName(p),
                        sizeBytes = new FileInfo(p).Length,
                        createdAt = File.GetCreationTimeUtc(p),
                        modifiedAt = File.GetLastWriteTimeUtc(p)
                    })
                    .OrderByDescending(p => p.createdAt)
                    .ToArray();

                return Results.Json(new { packages }, s_jsonOptions);
            },
            "Failed to list packages",
            includeExceptionMessage: true);
        })
        .RequireAnyPermission(UserPermission.ExportData, UserPermission.ManageStorage);

        // ==================== DELETE PACKAGE ====================

        // Delete a package file.
        // DELETE /api/packaging/{fileName}
        app.MapDelete("/api/packaging/{fileName}", async (string fileName, string? directory) =>
        {
            return await EndpointHelpers.GuardAsync(async () =>
            {
                if (fileName.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]) >= 0)
                {
                    return Results.BadRequest(new { error = "Invalid file name." });
                }

                var packagesDir = packagesRoot;
                if (!string.IsNullOrWhiteSpace(directory))
                {
                    if (!TryResolvePathWithinBase(directory, packagesRoot, out var resolvedPackagesDirectory))
                    {
                        return Results.BadRequest(new { error = "Invalid directory: path must stay within the packages root." });
                    }

                    packagesDir = resolvedPackagesDirectory;
                }

                if (!TryResolvePackageFile(fileName, packagesDir, out var fullPath))
                {
                    return Results.BadRequest(new { error = "Invalid file name." });
                }

                if (!File.Exists(fullPath))
                    return Results.NotFound(new { error = $"Package not found: {fileName}" });

                File.Delete(fullPath);

                return Results.Ok(new { message = $"Package deleted: {fileName}" });
            },
            "Failed to delete package",
            includeExceptionMessage: true);
        }).RequirePermission(UserPermission.ManageStorage);

        // ==================== PACKAGE DOWNLOAD ====================

        //
        // Download a package file.
        // GET /api/packaging/download/{fileName}
        app.MapGet("/api/packaging/download/{fileName}", async (string fileName, string? directory) =>
        {
            return await EndpointHelpers.GuardAsync(async () =>
            {
                if (fileName.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]) >= 0)
                {
                    return Results.BadRequest("Invalid file name.");
                }

                var packagesDir = packagesRoot;
                if (!string.IsNullOrWhiteSpace(directory))
                {
                    if (!TryResolvePathWithinBase(directory, packagesRoot, out var resolvedPackagesDirectory))
                    {
                        return Results.BadRequest("Invalid directory path.");
                    }

                    packagesDir = resolvedPackagesDirectory;
                }

                if (!TryResolvePackageFile(fileName, packagesDir, out var fullPath))
                {
                    return Results.BadRequest("Invalid file name.");
                }

                if (!File.Exists(fullPath))
                {
                    return Results.NotFound($"Package not found: {fileName}");
                }

                var contentType = fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                    ? "application/zip"
                    : fileName.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase)
                        ? "application/gzip"
                        : "application/octet-stream";

                return Results.File(fullPath, contentType, fileName);
            },
            "Failed to download package",
            includeExceptionMessage: true);
        })
        .RequireAnyPermission(UserPermission.ExportData, UserPermission.ManageStorage);
    }

    private static PackageFormat ParseFormat(string? format)
    {
        return format?.ToLowerInvariant() switch
        {
            "zip" => PackageFormat.Zip,
            "tar.gz" or "targz" or "tgz" => PackageFormat.TarGz,
            "7z" or "7zip" => PackageFormat.SevenZip,
            _ => PackageFormat.Zip
        };
    }

    private static PackageCompressionLevel ParseCompression(string? level)
    {
        return level?.ToLowerInvariant() switch
        {
            "none" => PackageCompressionLevel.None,
            "fast" => PackageCompressionLevel.Fast,
            "balanced" => PackageCompressionLevel.Balanced,
            "maximum" or "max" => PackageCompressionLevel.Maximum,
            _ => PackageCompressionLevel.Balanced
        };
    }

    /// <summary>
    /// Resolves a package file name to a path that is a direct child of
    /// <paramref name="packagesDirectory"/>. Rejecting separators alone is not enough: a
    /// drive-relative name such as <c>C:x</c> (Windows) or <c>..</c> contains none, yet resolves
    /// outside the directory, so the resolved parent is compared against the directory itself.
    /// </summary>
    internal static bool TryResolvePackageFile(string fileName, string packagesDirectory, out string resolvedPath)
    {
        resolvedPath = string.Empty;
        if (string.IsNullOrWhiteSpace(fileName)
            || fileName is "." or ".."
            || fileName.IndexOfAny(['/', '\\', ':']) >= 0)
        {
            return false;
        }

        try
        {
            var fullDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(packagesDirectory));
            var fullCandidate = Path.GetFullPath(Path.Combine(fullDirectory, fileName));
            var parent = Path.GetDirectoryName(fullCandidate);
            if (parent is null
                || !Path.TrimEndingDirectorySeparator(parent).Equals(fullDirectory, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            resolvedPath = fullCandidate;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    internal static bool TryResolveImportDestination(string? requested, string root, out string destination)
    {
        destination = string.Empty;
        try
        {
            var guard = new Meridian.Core.IO.RootedPathGuard(root);
            var relative = string.IsNullOrWhiteSpace(requested) ? "."
                : Path.GetRelativePath(guard.RootPath, Path.GetFullPath(requested, guard.RootPath));
            if (relative == ".")
            {
                guard.EnsurePath(guard.RootPath);
                destination = guard.RootPath;
                return true;
            }

            var parts = relative.Split(Path.DirectorySeparatorChar);
            if (parts[0] != "imports" || parts.Any(part => part.StartsWith('.') || part.StartsWith('_')))
                return false;
            destination = guard.ResolvePath(parts);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool TryResolvePathWithinBase(string candidatePath, string basePath, out string resolvedPath)
    {
        resolvedPath = string.Empty;
        if (string.IsNullOrWhiteSpace(candidatePath))
            return false;

        try
        {
            var fullBasePath = Path.GetFullPath(basePath);
            var fullCandidatePath = Path.IsPathRooted(candidatePath)
                ? Path.GetFullPath(candidatePath)
                : Path.GetFullPath(Path.Combine(fullBasePath, candidatePath));
            new Meridian.Core.IO.RootedPathGuard(fullBasePath).EnsurePath(fullCandidatePath);
            resolvedPath = fullCandidatePath;
            return true;
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>
/// Request model for package creation.
/// </summary>
public sealed record PackageRequest(
    string? Name,
    string? Description,
    string? OutputDirectory,
    string[]? Symbols,
    string[]? EventTypes,
    DateTime? StartDate,
    DateTime? EndDate,
    string? Format,
    string? CompressionLevel,
    bool? IncludeQualityReport,
    bool? IncludeDataDictionary,
    bool? IncludeLoaderScripts,
    bool? VerifyChecksums,
    string[]? Tags,
    Dictionary<string, string>? CustomMetadata
);

/// <summary>
/// Request model for package import.
/// </summary>
public sealed record ImportRequest(
    string PackagePath,
    string? DestinationDirectory,
    bool? ValidateChecksums,
    bool? MergeWithExisting
);

/// <summary>
/// Request model for package validation.
/// </summary>
public sealed record ValidateRequest(
    string PackagePath
);
