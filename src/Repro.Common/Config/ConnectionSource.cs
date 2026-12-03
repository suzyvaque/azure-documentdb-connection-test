using Azure.Identity;
using Azure.Security.KeyVault.Secrets;

namespace Repro.Common.Config;

/// <summary>
/// Resolves the connection string of a target: MONGO_CONN env var (any target), else the target's Key Vault secret in
/// REPRO_KV_NAME using the VM's managed identity. Target = argument, else REPRO_TARGET env var, else "lab".
///   lab   -> docdb-conn        (the 2-shard repro cluster)
///   docdb -> bench-docdb-conn  (the 1-shard capability-benchmark cluster)
///   mongo -> bench-mongo-conn  (self-managed MongoDB 8.0 replica set)
/// The value is never logged or written to disk.
/// </summary>
public static class ConnectionSource
{
    public const string SecretName = "docdb-conn";

    public static string CurrentTarget(string? target = null) =>
        (string.IsNullOrWhiteSpace(target) ? Environment.GetEnvironmentVariable("REPRO_TARGET") : target)?.Trim().ToLowerInvariant() switch
        {
            null or "" or "lab" => "lab",
            "docdb" => "docdb",
            "mongo" => "mongo",
            var t => throw new ArgumentException($"Unknown target '{t}' (lab|docdb|mongo)."),
        };

    public static string SecretFor(string target) => CurrentTarget(target) switch
    {
        "docdb" => "bench-docdb-conn",
        "mongo" => "bench-mongo-conn",
        _ => SecretName,
    };

    public static async Task<string> ResolveAsync(CancellationToken ct = default) => await ResolveAsync(null, ct).ConfigureAwait(false);

    public static async Task<string> ResolveAsync(string? target, CancellationToken ct = default)
    {
        var env = Environment.GetEnvironmentVariable("MONGO_CONN");
        if (!string.IsNullOrWhiteSpace(env)) return env.Trim();

        var kv = Environment.GetEnvironmentVariable("REPRO_KV_NAME");
        if (string.IsNullOrWhiteSpace(kv))
            throw new InvalidOperationException("Set MONGO_CONN or REPRO_KV_NAME (vm-setup.ps1 sets REPRO_KV_NAME on the VMs).");

        var client = new SecretClient(new Uri($"https://{kv}.vault.azure.net/"), new ManagedIdentityCredential(ManagedIdentityId.SystemAssigned));
        var secret = await client.GetSecretAsync(SecretFor(CurrentTarget(target)), cancellationToken: ct).ConfigureAwait(false);
        return secret.Value.Value;
    }
}
