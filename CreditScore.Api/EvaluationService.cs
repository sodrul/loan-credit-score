using System.Security.Claims;
using System.Text.Json;
using CreditScore.Engine;
using CreditScore.Infrastructure;

public sealed class EvaluationService(IStore store, FactLoader loader, SensitiveData protection)
{
    public static string Tenant(ClaimsPrincipal user, string? org)
    {
        var code = OrganizationCode(org);
        if (!HasTenant(user, code)) throw new AccessException();
        return code;
    }
    public async Task<Snapshot> Snapshot(string org, int? version, CancellationToken ct) =>
        await store.Snapshot(org, version, ct) ?? throw new ResourceException(version is null ? "Unknown organization" : "Unknown configuration version");

    public async Task<EvaluationResponse> Evaluate(ClaimsPrincipal user, ScoreRequest request, CancellationToken ct)
    {
        var org = OrganizationCode(request.OrganizationCode);
        if (!HasTenant(user, org))
        {
            await Snapshot(org, null, ct);
            throw new AccessException();
        }
        var fields = Parse(request);
        var accountKey = AccountKey(org, request.AccountNo);
        var inputHash = protection.Fingerprint(org, "request", Data.Write(new { request.AccountNo, fields }));
        if (await store.Find(org, request.RequestId, ct) is { } previous) return Existing(previous);
        var live = await Snapshot(org, null, ct);
        var card = live.Card();
        ValidateFields(card, fields);
        var timestamp = DateTimeOffset.UtcNow;
        var facts = await loader.Load(org, card, request.AccountNo, fields, ct);
        var evaluation = Scoring.Evaluate(card, facts, timestamp);
        var row = new Saved(org, request.RequestId, inputHash, accountKey,
            $"••••{request.AccountNo[^Math.Min(4, request.AccountNo.Length)..]}", live.Version, live.Hash, timestamp,
            protection.Encrypt(Data.Write(facts), Context(org, request.RequestId, live.Hash)), Data.Write(evaluation));
        return Existing(await store.Save(row, ct));

        EvaluationResponse Existing(Saved saved) => saved.InputHash == inputHash ? EvaluationResponse.From(saved)
            : throw new ConflictException("Request ID already exists with a different payload");
    }

    public async Task<Evaluation> Simulate(string org, Scorecard card, ScoreRequest request, CancellationToken ct)
    {
        var fields = Parse(request);
        Validation.Check(card);
        ValidateFields(card, fields);
        var facts = await loader.Load(org, card, request.AccountNo, fields, ct);
        return Scoring.Evaluate(card, facts, DateTimeOffset.UtcNow);
    }

    public async Task<ReplayResult> Replay(string org, Guid id, CancellationToken ct)
    {
        var saved = await Find(org, id, ct);
        var snapshot = await Snapshot(org, saved.ConfigVersion, ct);
        if (snapshot.Hash != saved.ConfigHash || Data.Hash(snapshot.Payload) != saved.ConfigHash)
            throw new InvalidOperationException("Snapshot integrity verification failed");
        var facts = Data.Read<Dictionary<string, JsonElement>>(protection.Decrypt(saved.FactsCipher,
            Context(org, id, saved.ConfigHash)));
        var result = Scoring.Evaluate(snapshot.Card(), facts, saved.EvaluatedAt);
        return new(Data.Write(result) == saved.ResultJson, saved.ConfigVersion, saved.ConfigHash, saved.EvaluatedAt, result);
    }

    public async Task<Saved> Find(string org, Guid id, CancellationToken ct) =>
        await store.Find(org, id, ct) ?? throw new ResourceException("Unknown evaluation");
    public string AccountKey(string org, string account) => protection.Fingerprint(org, "account", account);

    private static string OrganizationCode(string? value)
    {
        var code = value?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(code) || code.Length > 32 || code.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-'))
            throw new ConfigurationException("Invalid organization code");
        return code;
    }

    private static bool HasTenant(ClaimsPrincipal user, string org) =>
        user.FindAll("organization").Any(claim => claim.Value == org);

    private static string Context(string org, Guid id, string hash) => $"{org}/{id:D}/{hash}";

    private static SortedDictionary<string, JsonElement> Parse(ScoreRequest request)
    {
        if (request.Extra?.Keys.Any(k => k.Equals("requestedAmount", StringComparison.OrdinalIgnoreCase)) == true ||
            request.Fields?.Keys.Any(k => k.Equals("requestedAmount", StringComparison.OrdinalIgnoreCase)) == true)
            throw new ConfigurationException("requestedAmount is not accepted by the eligibility endpoint");
        if (request.Extra?.Count > 0) throw new ConfigurationException("Unknown top-level request field");
        if (request.RequestId == Guid.Empty || string.IsNullOrEmpty(request.AccountNo) ||
            request.AccountNo.Length > 32 || !request.AccountNo.All(char.IsAsciiDigit))
            throw new ConfigurationException("A request UUID and numeric account number are required");
        var fields = new SortedDictionary<string, JsonElement>(request.Fields ?? [], StringComparer.Ordinal);
        Add("aggregate_emi_of_other_bank", request.AggregateEmiOfOtherBank);
        Add("aggregate_card_limit_of_other_bank", request.AggregateCardLimitOfOtherBank);
        return fields;

        void Add(string key, JsonElement? value)
        {
            if (value is { } field && !fields.TryAdd(key, field))
                throw new ConfigurationException($"Field {key} was supplied twice");
        }
    }

    private static void ValidateFields(Scorecard card, SortedDictionary<string, JsonElement> supplied)
    {
        var allowed = card.Facts.Where(f => f.Expression is null && f.Source is null).ToDictionary(f => f.Code);
        foreach (var (key, value) in supplied)
        {
            if (!allowed.TryGetValue(key, out var fact)) throw new ConfigurationException($"Unknown request field {key}");
            var typed = Expressions.Typed(fact.Type, value);
            if (key is "aggregate_emi_of_other_bank" or "aggregate_card_limit_of_other_bank" && typed is decimal number && number < 0)
                throw new ConfigurationException($"{key} must be nonnegative");
        }
    }
}
