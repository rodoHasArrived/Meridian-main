using Meridian.Core.Config;
using Meridian.Contracts.Api;
using Meridian.ProviderSdk;
using Meridian.DataIntegration.Credentials;

namespace Meridian.Application.ProviderRouting;

/// <summary>
/// CRUD service for provider connections stored in application configuration.
/// </summary>
public sealed class ProviderConnectionService
{
    private readonly UI.ConfigStore _store;
    private readonly ProviderCredentialOwnershipPolicy _ownershipPolicy;
    private readonly ProviderRuntimeCredentialMutationGuard _mutationGuard;
    private readonly TimeProvider _time;

    public ProviderConnectionService(UI.ConfigStore store, ProviderCredentialOwnershipPolicy? ownershipPolicy = null,
        ProviderRuntimeCredentialMutationGuard? mutationGuard = null, TimeProvider? timeProvider = null)
    {
        _store = store;
        _time = timeProvider ?? TimeProvider.System;
        _ownershipPolicy = ownershipPolicy ?? ProviderCredentialOwnershipPolicy.ForCurrentEnvironment();
        _mutationGuard = mutationGuard ?? new(store, _ownershipPolicy);
    }

    public Task<IReadOnlyList<ProviderConnectionDto>> GetConnectionsAsync(CancellationToken ct = default)
    {
        var cfg = _store.Load();
        var connections = (cfg.ProviderConnections?.Connections ?? Array.Empty<ProviderConnectionConfig>())
            .Select(ProviderRoutingMapper.ToDto)
            .ToArray();
        return Task.FromResult<IReadOnlyList<ProviderConnectionDto>>(connections);
    }

    /// <summary>Lists only connections with retained ownership matching the authorized tenant.</summary>
    public Task<IReadOnlyList<ProviderConnectionDto>> GetConnectionsForTenantAsync(string tenantId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ct.ThrowIfCancellationRequested();
        var connections = (_store.Load().ProviderConnections?.Connections ?? [])
            .GroupBy(connection => connection.ConnectionId, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() == 1).Select(group => group.Single())
            .Where(connection => string.Equals(connection.TenantId, tenantId.Trim(), StringComparison.Ordinal))
            .Select(ProviderRoutingMapper.ToDto).ToArray();
        return Task.FromResult<IReadOnlyList<ProviderConnectionDto>>(connections);
    }

    public Task<ProviderConnectionDto?> GetConnectionAsync(string connectionId, CancellationToken ct = default)
    {
        var connection = (_store.Load().ProviderConnections?.Connections ?? Array.Empty<ProviderConnectionConfig>())
            .FirstOrDefault(c => string.Equals(c.ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase));
        return Task.FromResult(connection is null ? null : ProviderRoutingMapper.ToDto(connection));
    }

    public Task<ProviderConnectionDto> UpsertAsync(CreateProviderConnectionRequest request, CancellationToken ct = default)
        => UpsertInternalAsync(request, null, null, ct);

    /// <summary>Creates or updates a connection for a server-authorized tenant. Legacy ownership is never inferred.</summary>
    public Task<ProviderConnectionDto> UpsertForTenantAsync(CreateProviderConnectionRequest request, string tenantId, string environment, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(environment);
        return UpsertInternalAsync(request, tenantId.Trim(), environment.Trim().ToLowerInvariant(), ct);
    }

    /// <summary>Resolves retained credential ownership only for the authorized tenant.</summary>
    public Task<ProviderCredentialScope?> GetCredentialScopeForTenantAsync(string connectionId, string tenantId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ct.ThrowIfCancellationRequested();
        var matches = (_store.Load().ProviderConnections?.Connections ?? [])
            .Where(c => string.Equals(c.ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase)).ToArray();
        var connection = matches.Length == 1 ? matches[0] : null;
        if (connection is null || !string.Equals(connection.TenantId, tenantId.Trim(), StringComparison.Ordinal))
            return Task.FromResult<ProviderCredentialScope?>(null);
        if (string.IsNullOrWhiteSpace(connection.ExternalAccountId) || string.IsNullOrWhiteSpace(connection.CredentialEnvironment))
            throw new InvalidDataException("Retained credential ownership is incomplete.");
        return Task.FromResult<ProviderCredentialScope?>(new ProviderCredentialScope(connection.TenantId!, connection.ConnectionId,
            connection.ExternalAccountId, connection.CredentialEnvironment));
    }

    private async Task<ProviderConnectionDto> UpsertInternalAsync(CreateProviderConnectionRequest request, string? tenantId, string? environment, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ProviderFamilyId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.DisplayName);

        var connectionId = string.IsNullOrWhiteSpace(request.ConnectionId)
            ? Guid.NewGuid().ToString("N")
            : request.ConnectionId.Trim();
        using var mutation = !request.Enabled && !string.IsNullOrWhiteSpace(request.ConnectionId)
            ? await AcquireRemovalLeaseAsync(connectionId, tenantId, ct).ConfigureAwait(false) : null;
        mutation?.ReleaseConfigurationLease();
        return await _store.UpdateRequiredAsync(cfg =>
        {
            var section = ProviderRoutingConfigExtensions.GetSection(cfg);
            var connections = (section.Connections ?? Array.Empty<ProviderConnectionConfig>()).ToList();

            if ((section.TemplateSetups ?? []).Any(draft => string.Equals(draft.ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("The connection identity is reserved for a template setup draft.");
            // Receipts and links recorded against a retired connection must keep resolving to it,
            // so a retired identity is never re-enabled, changed or reused.
            if (IsRetiredIdentity(section, connectionId))
                throw new InvalidOperationException("The connection was retired. Its identity cannot be changed or reused.");

            if (connections.Count(c => string.Equals(c.ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase)) > 1)
                throw new InvalidOperationException("Connection ownership is ambiguous.");
            var existingIndex = connections.FindIndex(c => string.Equals(c.ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase));
            var existing = existingIndex >= 0 ? connections[existingIndex] : null;
            if (existing is not null && !string.Equals(existing.TenantId, tenantId, StringComparison.Ordinal))
                throw new InvalidOperationException("Connection ownership does not match the authorized tenant.");
            // Scoped vault keys hash the connection ID exactly, so a case-variant update keeps the
            // retained identity instead of orphaning the credentials stored under it.
            if (existing is not null)
                connectionId = existing.ConnectionId;
            if (tenantId is not null)
            {
                // Retain the provider's canonical environment (for example QuickBooks `live` becomes
                // `production`); the scoped vault refuses any other spelling of the same environment.
                var descriptor = ProviderCredentialCatalog.Find(request.ProviderFamilyId);
                environment = descriptor?.NormalizeEnvironment(environment) ?? environment;
                var scope = new ProviderCredentialScope(tenantId, connectionId, request.ExternalAccountId ?? string.Empty, environment!);
                // Retained environments are part of the exact vault ownership key, including OAuth
                // records that may use a legacy alias. Changing that identity requires an explicit
                // migration of both configuration and secrets; ordinary updates must fail closed.
                if (existing is not null && (existing.ExternalAccountId != scope.ExternalAccountId || existing.CredentialEnvironment != scope.Environment ||
                    !string.Equals(existing.ProviderFamilyId, request.ProviderFamilyId.Trim(), StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("Existing credential ownership cannot be reassigned.");
                // A provider-wide or caller-supplied vault reference is not ownership evidence.
                if (!string.IsNullOrWhiteSpace(request.CredentialReference) && request.CredentialReference != existing?.CredentialReference)
                    throw new InvalidOperationException("Credential references must be assigned by the scoped credential workflow.");
                connectionId = scope.ConnectionId;
                request = request with { ExternalAccountId = scope.ExternalAccountId };
            }

            var next = new ProviderConnectionConfig(
                ConnectionId: connectionId,
                ProviderFamilyId: request.ProviderFamilyId.Trim(),
                DisplayName: request.DisplayName.Trim(),
                ConnectionType: ProviderRoutingMapper.ParseEnum(request.ConnectionType, ProviderConnectionType.DataVendor),
                ConnectionMode: ProviderRoutingMapper.ParseEnum(request.ConnectionMode, ProviderConnectionMode.ReadOnly),
                Enabled: request.Enabled,
                CredentialReference: request.CredentialReference,
                // Retained as stated, without surrounding or repeated whitespace; blank states nothing.
                InstitutionId: ProviderInstitutionIdentity.ValidateLabel(request.InstitutionId),
                ExternalAccountId: request.ExternalAccountId,
                Scope: ProviderRoutingMapper.ToConnectionScope(request.Scope),
                Tags: request.Tags,
                Description: request.Description,
                // Only certification establishes production readiness; a caller cannot assert it.
                ProductionReady: existing?.ProductionReady ?? false,
                TenantId: tenantId,
                CredentialEnvironment: environment)
            { SetupTemplate = existing?.SetupTemplate, TemplateSetupId = existing?.TemplateSetupId };
            // A caller that does not know about the list must not silently drop accounts from it.
            if ((request.Accounts ?? existing?.Accounts) is { } listed)
                next = next with { Accounts = ProviderConnectionAccounts.Validate(listed, next.ExternalAccountId) };

            if (existingIndex >= 0)
                connections[existingIndex] = next;
            else
                connections.Add(next);

            return (cfg with
            {
                ProviderConnections = section with
                {
                    Connections = connections.ToArray(),
                    OwnershipRequiredProviders = tenantId is null ? section.OwnershipRequiredProviders
                        : (section.OwnershipRequiredProviders ?? []).Append(ProviderCredentialCatalog.NormalizeProviderId(next.ProviderFamilyId))
                            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
                }
            }, ProviderRoutingMapper.ToDto(next));
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// States, corrects or clears the institution label on a connection the tenant owns, and changes
    /// nothing else: not its account, credentials, mode, readiness or bindings. The label decides
    /// which connections count as one institution, so it is a configuration change and not a display
    /// preference. Returns null when the tenant owns no such connection.
    /// </summary>
    public Task<ProviderConnectionDto?> SetInstitutionForTenantAsync(
        string connectionId, string tenantId, string? institutionId, CancellationToken ct = default)
    {
        var label = ProviderInstitutionIdentity.ValidateLabel(institutionId);
        return ChangeOwnedAsync(connectionId, tenantId, "institution", existing =>
            string.Equals(existing.InstitutionId, label, StringComparison.Ordinal) ? existing : existing with { InstitutionId = label }, ct);
    }

    /// <summary>
    /// Replaces the list of accounts a connection the tenant owns reaches, and changes nothing else: not the
    /// account its credentials are held under, its bindings or its order routing. Refused with
    /// <see cref="ProviderConnectionAccountsChangedException"/> when <paramref name="expected"/> is not the
    /// retained list, so a stale editor cannot turn an account back on. Returns null when the tenant owns no
    /// such connection.
    /// </summary>
    public Task<ProviderConnectionDto?> SetAccountsForTenantAsync(string connectionId, string tenantId,
        IReadOnlyList<ProviderConnectionAccountDto> accounts, IReadOnlyList<ProviderConnectionAccountDto> expected, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(accounts);
        ArgumentNullException.ThrowIfNull(expected);
        return ChangeOwnedAsync(connectionId, tenantId, "account list", existing =>
        {
            // The raw list is compared, not a cleaned one, so a damaged list can be replaced by who saw it.
            if (!expected.SequenceEqual(existing.Accounts ?? ProviderConnectionAccounts.Of(existing)))
                throw new ProviderConnectionAccountsChangedException();
            var next = ProviderConnectionAccounts.Validate(accounts, existing.ExternalAccountId);
            return existing.Accounts is { } retained && next.SequenceEqual(retained) ? existing : existing with { Accounts = next };
        }, ct);
    }

    private async Task<ProviderConnectionDto?> ChangeOwnedAsync(string connectionId, string tenantId, string what,
        Func<ProviderConnectionConfig, ProviderConnectionConfig> change, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        var tenant = tenantId.Trim();

        return await _store.UpdateRequiredAsync(cfg =>
        {
            var section = ProviderRoutingConfigExtensions.GetSection(cfg);
            var connections = (section.Connections ?? Array.Empty<ProviderConnectionConfig>()).ToList();
            var matches = connections
                .Where(c => string.Equals(c.ConnectionId, connectionId.Trim(), StringComparison.OrdinalIgnoreCase))
                .ToArray();
            // A retired connection is evidence; what it stated is part of what was retained.
            if (matches.Length == 0)
            {
                if (IsRetiredIdentity(section, connectionId) && (section.RetiredConnections ?? []).Any(c =>
                    string.Equals(c.ConnectionId, connectionId.Trim(), StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(c.TenantId, tenant, StringComparison.Ordinal)))
                    throw new InvalidOperationException($"The connection was retired. Its retained {what} cannot be changed.");
                return (cfg, (ProviderConnectionDto?)null);
            }

            // Another owner's connection is reported exactly as a missing one, including when the
            // identifier is duplicated among other owners.
            if (!matches.Any(c => string.Equals(c.TenantId, tenant, StringComparison.Ordinal)))
                return (cfg, (ProviderConnectionDto?)null);
            if (matches.Length > 1)
                throw new InvalidOperationException("Connection ownership is ambiguous.");
            var existing = matches[0];
            var next = change(existing);
            if (ReferenceEquals(next, existing))
                return (cfg, ProviderRoutingMapper.ToDto(existing));

            connections[connections.IndexOf(existing)] = next;
            return (cfg with { ProviderConnections = section with { Connections = connections.ToArray() } },
                ProviderRoutingMapper.ToDto(next));
        }, ct).ConfigureAwait(false);
    }

    /// <summary>Retires the connection. Deletion keeps a tombstone; see <see cref="RetireAsync"/>.</summary>
    public Task<bool> DeleteAsync(string connectionId, CancellationToken ct = default)
        => RetireInternalAsync(connectionId, null, null, ct);

    /// <summary>Retires the connection after matching its retained tenant owner; deletion keeps a tombstone.</summary>
    public Task<bool> DeleteForTenantAsync(string connectionId, string tenantId, CancellationToken ct = default)
        => RetireForTenantAsync(connectionId, tenantId, null, ct);

    /// <summary>
    /// Removes the connection from routing, bindings, certification and runtime credentials, and keeps
    /// a tombstone with its family, external account and credential environment. Vault secrets are
    /// deleted separately by the scoped credential workflow.
    /// </summary>
    public Task<bool> RetireAsync(string connectionId, string? retiredBy = null, CancellationToken ct = default)
        => RetireInternalAsync(connectionId, null, retiredBy, ct);

    /// <summary>Retires a connection only after matching its retained tenant owner.</summary>
    public Task<bool> RetireForTenantAsync(string connectionId, string tenantId, string? retiredBy = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        return RetireInternalAsync(connectionId, tenantId.Trim(), retiredBy, ct);
    }

    /// <summary>Lists retired connections owned by the authorized tenant.</summary>
    public Task<IReadOnlyList<ProviderConnectionDto>> GetRetiredConnectionsForTenantAsync(string tenantId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ct.ThrowIfCancellationRequested();
        var retired = (_store.Load().ProviderConnections?.RetiredConnections ?? [])
            .Where(connection => string.Equals(connection.TenantId, tenantId.Trim(), StringComparison.Ordinal))
            .Select(ProviderRoutingMapper.ToDto).ToArray();
        return Task.FromResult<IReadOnlyList<ProviderConnectionDto>>(retired);
    }

    internal static bool IsRetiredIdentity(ProviderConnectionsConfig section, string connectionId)
        => (section.RetiredConnections ?? []).Any(c => string.Equals(c.ConnectionId, connectionId.Trim(), StringComparison.OrdinalIgnoreCase));

    private async Task<ProviderRuntimeCredentialMutationGuard.MutationLease?> AcquireRemovalLeaseAsync(string connectionId, string? tenantId, CancellationToken ct)
    {
        if (!_ownershipPolicy.RequireExplicitOwnership)
            return null;
        var matches = (_store.LoadRequired().ProviderConnections?.Connections ?? [])
            .Where(connection => string.Equals(connection.ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length == 0)
            return null;
        if (matches.Length != 1 || matches[0].TenantId != tenantId)
            throw new InvalidOperationException("Connection ownership does not match the authorized tenant.");
        var connection = matches[0];
        if (!_ownershipPolicy.ProhibitsLegacy(connection.ProviderFamilyId) || connection.TenantId is null)
            return null;
        return await _mutationGuard.AcquireForConnectionAsync(connection.ProviderFamilyId,
            connection.ConnectionId, connection.TenantId, ct).ConfigureAwait(false);
    }

    private async Task<bool> RetireInternalAsync(string connectionId, string? tenantId, string? retiredBy, CancellationToken ct)
    {
        using var mutation = await AcquireRemovalLeaseAsync(connectionId, tenantId, ct).ConfigureAwait(false);
        mutation?.ReleaseConfigurationLease();
        return await _store.UpdateRequiredAsync(cfg =>
        {
            var section = ProviderRoutingConfigExtensions.GetSection(cfg);
            var connections = (section.Connections ?? Array.Empty<ProviderConnectionConfig>()).ToList();
            if (connections.Any(c => string.Equals(c.ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(c.TenantId, tenantId, StringComparison.Ordinal)))
                throw new InvalidOperationException("Connection ownership does not match the authorized tenant.");
            if (connections.Count(c => string.Equals(c.ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase)) > 1)
                throw new InvalidOperationException("Connection ownership is ambiguous.");
            var removedOwners = connections.Where(c => string.Equals(c.ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase) &&
                (c.TenantId is not null || c.CredentialEnvironment is not null))
                .Select(c => ProviderCredentialCatalog.NormalizeProviderId(c.ProviderFamilyId)).ToArray();
            var retiring = connections.SingleOrDefault(c => string.Equals(c.ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase));
            if (retiring is null)
                return (cfg, false);
            connections.Remove(retiring);
            var tombstone = retiring with
            {
                Enabled = false,
                ProductionReady = false,
                CredentialReference = null,
                RetiredAt = _time.GetUtcNow(),
                RetiredBy = string.IsNullOrWhiteSpace(retiredBy) ? null : retiredBy.Trim()
            };

            var bindings = (section.Bindings ?? Array.Empty<ProviderBindingConfig>())
                .Where(b => !string.Equals(b.ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase))
                .ToArray();

            var certifications = (section.Certifications ?? Array.Empty<ProviderCertificationConfig>())
                .Where(c => !string.Equals(c.ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase))
                .ToArray();

            return (cfg with
            {
                ProviderConnections = section with
                {
                    Connections = connections.ToArray(),
                    RuntimeCredentials = _ownershipPolicy.RequireExplicitOwnership
                        ? section.RuntimeCredentials?.Where(binding => !string.Equals(binding.ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase)).ToArray()
                        : section.RuntimeCredentials,
                    OwnershipRequiredProviders = removedOwners.Length == 0 ? section.OwnershipRequiredProviders
                        : (section.OwnershipRequiredProviders ?? []).Concat(removedOwners).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                    Bindings = bindings,
                    Certifications = certifications,
                    RetiredConnections = [.. section.RetiredConnections ?? [], tombstone]
                }
            }, true);
        }, ct).ConfigureAwait(false);
    }
}

/// <summary>The retained account list is not the one the operator was editing.</summary>
public sealed class ProviderConnectionAccountsChangedException()
    : InvalidOperationException("The account list changed since it was loaded. Reload it before saving.");
