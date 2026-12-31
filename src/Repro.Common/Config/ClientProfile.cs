using MongoDB.Driver;
using MongoDB.Driver.Core.Configuration;
using Polly;
using Polly.Retry;

namespace Repro.Common.Config;

public enum ProfileKind { Bp, Customer }

/// <summary>
/// Client profiles (README "Client profiles"):
///   bp       ServerSelectionTimeout 30 s, HeartbeatInterval 5 s, ConnectTimeout 10 s, SocketTimeout 60 s,
///            MaxConnectionIdleTime 60 s, RetryReads true. No Polly.
///   customer ConnectTimeout 30 s + Polly 5 retries (exponential backoff); everything else as the
///            connection string / driver defaults (incl. MaxConnectionIdleTime) unless overridden.
/// Common: new MongoClient per task, MaxConnectionPoolSize=1, MinConnectionPoolSize=0.
/// </summary>
public sealed class ClientProfile
{
    public required ProfileKind Kind { get; init; }
    public int MaxPoolSize { get; init; } = 1;
    public int MinPoolSize { get; init; } = 0;
    /// <summary>Override for MaxConnectionIdleTime (customer profile only); null = keep connection string / driver default.</summary>
    public TimeSpan? CustomerMaxIdle { get; init; }
    public int RetryCount { get; init; } = 5;
    public TimeSpan RetryBaseDelay { get; init; } = TimeSpan.FromSeconds(1);

    public string Name => Kind == ProfileKind.Bp ? "bp" : "customer";

    public static ClientProfile Parse(string name, TimeSpan? customerMaxIdle = null, int retryCount = 5, int retryBaseMs = 1000) =>
        name.ToLowerInvariant() switch
        {
            "bp" => new ClientProfile { Kind = ProfileKind.Bp },
            "customer" => new ClientProfile
            {
                Kind = ProfileKind.Customer,
                CustomerMaxIdle = customerMaxIdle,
                RetryCount = retryCount,
                RetryBaseDelay = TimeSpan.FromMilliseconds(retryBaseMs),
            },
            _ => throw new ArgumentException($"Unknown profile '{name}' (bp|customer)."),
        };

    public MongoClientSettings BuildSettings(string connectionString, Action<ClusterBuilder>? configureCluster = null)
    {
        var s = MongoClientSettings.FromConnectionString(connectionString);
        s.MaxConnectionPoolSize = MaxPoolSize;
        s.MinConnectionPoolSize = MinPoolSize;
        s.ApplicationName = "repro-" + Name;

        if (Kind == ProfileKind.Bp)
        {
            s.ServerSelectionTimeout = TimeSpan.FromSeconds(30);
            s.HeartbeatInterval = TimeSpan.FromSeconds(5);
            s.ConnectTimeout = TimeSpan.FromSeconds(10);
            s.SocketTimeout = TimeSpan.FromSeconds(60);
            s.MaxConnectionIdleTime = TimeSpan.FromSeconds(60);
            s.RetryReads = true;
        }
        else
        {
            s.ConnectTimeout = TimeSpan.FromSeconds(30);
            if (CustomerMaxIdle is { } idle) s.MaxConnectionIdleTime = idle;
        }

        if (Repro.Common.Probe.LocalCa.For(new MongoUrl(connectionString)) is { } localCa)
        {
            var ssl = s.SslSettings?.Clone() ?? new SslSettings();
            ssl.ServerCertificateValidationCallback = localCa;
            s.SslSettings = ssl;
        }

        if (configureCluster is not null) s.ClusterConfigurator = configureCluster;
        return s;
    }

    /// <summary>Effective settings for the run header (no host, no credentials).</summary>
    public static IEnumerable<KeyValuePair<string, string>> Describe(MongoClientSettings s) => new Dictionary<string, string>
    {
        ["serverSelectionTimeoutMs"] = ((int)s.ServerSelectionTimeout.TotalMilliseconds).ToString(),
        ["heartbeatMs"] = ((int)s.HeartbeatInterval.TotalMilliseconds).ToString(),
        ["connectTimeoutMs"] = ((int)s.ConnectTimeout.TotalMilliseconds).ToString(),
        ["socketTimeoutMs"] = ((int)s.SocketTimeout.TotalMilliseconds).ToString(),
        ["maxIdleMs"] = ((long)s.MaxConnectionIdleTime.TotalMilliseconds).ToString(),
        ["retryReads"] = s.RetryReads.ToString().ToLowerInvariant(),
        ["retryWrites"] = s.RetryWrites.ToString().ToLowerInvariant(),
        ["maxPool"] = s.MaxConnectionPoolSize.ToString(),
        ["minPool"] = s.MinConnectionPoolSize.ToString(),
    };

    /// <summary>customer: Polly retry (exponential backoff); bp: no extra retry layer.</summary>
    public ResiliencePipeline BuildRetryPipeline(Action<int, Exception?>? onRetry = null)
    {
        if (Kind == ProfileKind.Bp) return ResiliencePipeline.Empty;
        return new ResiliencePipelineBuilder()
            .AddRetry(new RetryStrategyOptions
            {
                MaxRetryAttempts = RetryCount,
                BackoffType = DelayBackoffType.Exponential,
                Delay = RetryBaseDelay,
                UseJitter = false,
                ShouldHandle = new PredicateBuilder()
                    .Handle<MongoConnectionException>()
                    .Handle<TimeoutException>()
                    .Handle<MongoExecutionTimeoutException>()
                    .Handle<IOException>(),
                OnRetry = a => { onRetry?.Invoke(a.AttemptNumber + 1, a.Outcome.Exception); return default; },
            })
            .Build();
    }
}
