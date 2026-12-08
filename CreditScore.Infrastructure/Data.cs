using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CreditScore.Engine;

namespace CreditScore.Infrastructure;

public static class Data
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public static string Write<T>(T value) => JsonSerializer.Serialize(value, Json);
    public static T Read<T>(string json) => JsonSerializer.Deserialize<T>(json, Json)
        ?? throw new ConfigurationException("Invalid JSON document");
    public static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
public sealed record Snapshot(string Org, int Version, string Hash, string Payload)
{
    public Scorecard Card() => Data.Read<Scorecard>(Payload);
    public static Snapshot Create(string org, int version, string payload) => new(org, version, Data.Hash(payload), payload);
}
public sealed record Saved(string Org, Guid RequestId, string InputHash, string AccountKey, string MaskedAccount,
    int ConfigVersion, string ConfigHash, DateTimeOffset EvaluatedAt, string FactsCipher, string ResultJson);
public sealed record Change(Guid Id, string Org, string Maker, int BaseVersion, string State, string Payload,
    string? Checker = null, string? Note = null);
public sealed record Audit(Guid ChangeId, string Actor, string Action, DateTimeOffset At, int? Version,
    string? BeforeHash, string? AfterHash, string? Note, string? BeforeJson, string AfterJson);
public sealed class ConflictException(string message) : Exception(message);
public sealed class AccessException : Exception;
public sealed class ResourceException(string message) : Exception(message);

public interface IStore
{
    Task<Snapshot?> Snapshot(string org, int? version, CancellationToken ct);
    Task<Saved?> Find(string org, Guid id, CancellationToken ct);
    Task<Saved[]> History(string org, string? accountKey, CancellationToken ct);
    Task<Saved> Save(Saved row, CancellationToken ct);
    Task<Change[]> Changes(string org, CancellationToken ct);
    Task<Audit[]> Audits(string org, CancellationToken ct);
    Task<Change> Mutate(string org, Guid id, string actor, string action, string? payload, string? note, CancellationToken ct);
}

public static class Workflow
{
    public static (Change Change, Snapshot? Publish, Audit Audit) Apply(string org, Guid id, string actor,
        string action, string? payload, string? note, Snapshot live, Change? change, bool hasOpen)
    {
        Snapshot? publish = null;
        var beforeJson = change?.Payload;
        if (action == "CREATE")
        {
            if (hasOpen) throw new ConflictException("Organization already has an open change");
            change = new(id, org, actor, live.Version, "DRAFT", payload ?? live.Payload);
        }
        else
        {
            if (change is null) throw new ResourceException("Unknown change");
            if (action is "UPDATE" or "SUBMIT")
            {
                if (change.Maker != actor) throw new AccessException();
                if (change.State != "DRAFT") throw new ConflictException("Change is not a draft");
                if (action == "UPDATE") change = change with { Payload = payload! };
                else
                {
                    Validation.Check(Data.Read<Scorecard>(change.Payload));
                    change = change with { State = "PENDING_APPROVAL" };
                }
            }
            else
            {
                if (change.Maker == actor) throw new AccessException();
                if (change.State != "PENDING_APPROVAL") throw new ConflictException("Change is not awaiting approval");
                if (action == "APPROVE")
                {
                    if (change.BaseVersion != live.Version) throw new ConflictException("The live version has changed");
                    Validation.Check(Data.Read<Scorecard>(change.Payload));
                    publish = global::CreditScore.Infrastructure.Snapshot.Create(org, live.Version + 1, change.Payload);
                }
                change = change with { State = action == "APPROVE" ? "APPROVED" : "REJECTED", Checker = actor, Note = note };
            }
        }
        return (change, publish, new(id, actor, action, DateTimeOffset.UtcNow, publish?.Version,
            live.Hash, publish?.Hash, note, beforeJson, change.Payload));
    }
}

public sealed class MemoryStore(IEnumerable<Snapshot> seeds) : IStore
{
    private readonly object sync = new();
    private readonly Dictionary<(string, int), Snapshot> snapshots = seeds.ToDictionary(x => (x.Org, x.Version));
    private readonly Dictionary<(string, Guid), Saved> evaluations = [];
    private readonly Dictionary<(string, Guid), Change> changes = [];
    private readonly List<(string Org, Audit Audit)> audit = [];
    private Snapshot? GetSnapshot(string org, int? version) => snapshots.Values
        .Where(x => x.Org == org && (version is null || x.Version == version)).MaxBy(x => x.Version);

    public Task<Snapshot?> Snapshot(string org, int? version, CancellationToken ct)
    { lock (sync) return Task.FromResult(GetSnapshot(org, version)); }
    public Task<Saved?> Find(string org, Guid id, CancellationToken ct)
    { lock (sync) return Task.FromResult(evaluations.GetValueOrDefault((org, id))); }
    public Task<Saved[]> History(string org, string? accountKey, CancellationToken ct)
    { lock (sync) return Task.FromResult(evaluations.Values.Where(x => x.Org == org && (accountKey is null || x.AccountKey == accountKey))
        .OrderByDescending(x => x.EvaluatedAt).Take(100).ToArray()); }
    public Task<Saved> Save(Saved row, CancellationToken ct)
    {
        lock (sync)
        {
            if (evaluations.TryAdd((row.Org, row.RequestId), row)) return Task.FromResult(row);
            return Task.FromResult(evaluations[(row.Org, row.RequestId)]);
        }
    }
    public Task<Change[]> Changes(string org, CancellationToken ct)
    { lock (sync) return Task.FromResult(changes.Values.Where(x => x.Org == org).ToArray()); }
    public Task<Audit[]> Audits(string org, CancellationToken ct)
    { lock (sync) return Task.FromResult(audit.Where(x => x.Org == org).Select(x => x.Audit).Reverse().ToArray()); }
    public Task<Change> Mutate(string org, Guid id, string actor, string action, string? payload, string? note, CancellationToken ct)
    {
        lock (sync)
        {
            var (change, publish, entry) = Workflow.Apply(org, id, actor, action, payload, note,
                GetSnapshot(org, null) ?? throw new ResourceException("Unknown organization"),
                changes.GetValueOrDefault((org, id)),
                changes.Values.Any(x => x.Org == org && x.State is "DRAFT" or "PENDING_APPROVAL"));
            changes[(org, id)] = change;
            if (publish is not null) snapshots.Add((org, publish.Version), publish);
            audit.Add((org, entry));
            return Task.FromResult(change);
        }
    }
}
