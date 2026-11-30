using Azure.Identity;
using Azure.Security.KeyVault.Secrets;

namespace Repro.Common.Config;

/// <summary>
/// Resolves the connection string: MONGO_CONN env var, else Key Vault secret 'docdb-conn' in
/// REPRO_KV_NAME using the VM's managed identity. The value is never logged or written to disk.
/// </summary>
public static class ConnectionSource
{
    public const string SecretName = "docdb-conn";

    public static async Task<string> ResolveAsync(CancellationToken ct = default)
    {
        var env = Environment.GetEnvironmentVariable("MONGO_CONN");
        if (!string.IsNullOrWhiteSpace(env)) return env.Trim();

        var kv = Environment.GetEnvironmentVariable("REPRO_KV_NAME");
        if (string.IsNullOrWhiteSpace(kv))
            throw new InvalidOperationException("Set MONGO_CONN or REPRO_KV_NAME (vm-setup.ps1 sets REPRO_KV_NAME on the VMs).");

        var client = new SecretClient(new Uri($"https://{kv}.vault.azure.net/"), new ManagedIdentityCredential(ManagedIdentityId.SystemAssigned));
        var secret = await client.GetSecretAsync(SecretName, cancellationToken: ct).ConfigureAwait(false);
        return secret.Value.Value;
    }
}
