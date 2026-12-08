using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CreditScore.Engine;
using CreditScore.Infrastructure;

public sealed record ScoreRequest(string OrganizationCode, Guid RequestId, string AccountNo,
    Dictionary<string, JsonElement>? Fields = null,
    [property: JsonPropertyName("aggregate_emi_of_other_bank")] JsonElement? AggregateEmiOfOtherBank = null,
    [property: JsonPropertyName("aggregate_card_limit_of_other_bank")] JsonElement? AggregateCardLimitOfOtherBank = null)
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; init; }
}
public sealed record EvaluationResponse(Guid EvaluationId, string OrganizationCode, string Account,
    int ConfigVersion, string ConfigHash, DateTimeOffset EvaluatedAt, string Status, string Decision,
    int? Score, string? Grade, decimal EligibleAmount, string Currency, string? LimitDriver,
    string[] ReasonCodes, string[] MissingFacts, GateResult[] Gates, CategoryResult[] Categories, TrialSummary Trials)
{
    public string RequestType => "ELIGIBILITY";
    public static EvaluationResponse From(Saved saved)
    {
        var result = Data.Read<Evaluation>(saved.ResultJson);
        return new(saved.RequestId, saved.Org, saved.MaskedAccount, saved.ConfigVersion, saved.ConfigHash,
            saved.EvaluatedAt, result.Status, result.Decision, result.Score, result.Grade, result.EligibleAmount,
            result.Currency, result.LimitDriver, result.ReasonCodes, result.MissingFacts,
            result.Gates, result.Categories, result.Trials);
    }
}
public sealed record DraftRequest(Scorecard? Scorecard);
public sealed record SimulationRequest(ScoreRequest Request, Guid? ChangeId);
public sealed record ReviewRequest(string? Note);
public sealed record ReplayResult(bool Matches, int ConfigVersion, string ConfigHash, DateTimeOffset EvaluatedAt, Evaluation Result);
public sealed record ConfigView(int ConfigVersion, string ConfigHash, Scorecard Scorecard);
public sealed record ChangeView(Guid Id, string Org, string Maker, int BaseVersion, string State, Scorecard Scorecard,
    string? Checker, string? Note)
{
    public static ChangeView From(Change change) => new(change.Id, change.Org, change.Maker, change.BaseVersion,
        change.State, Data.Read<Scorecard>(change.Payload), change.Checker, change.Note);
}

public sealed class SensitiveData
{
    private readonly byte[] encryptionKey;
    private readonly byte[] lookupKey;

    public SensitiveData(byte[] master)
    {
        if (master.Length != 32) throw new InvalidOperationException("Security:MasterKey must contain 32 base64-encoded bytes.");
        encryptionKey = HMACSHA256.HashData(master, "credit-score/encryption/v1"u8);
        lookupKey = HMACSHA256.HashData(master, "credit-score/lookup/v1"u8);
    }

    public string Fingerprint(string org, string purpose, string value) =>
        Convert.ToHexString(HMACSHA256.HashData(lookupKey, Encoding.UTF8.GetBytes(Data.Write(new[] { org, purpose, value }))));

    public string Encrypt(string plaintext, string context)
    {
        var message = Encoding.UTF8.GetBytes(plaintext);
        var bytes = new byte[28 + message.Length];
        RandomNumberGenerator.Fill(bytes.AsSpan(0, 12));
        using var aes = new AesGcm(encryptionKey, 16);
        aes.Encrypt(bytes.AsSpan(0, 12), message, bytes.AsSpan(28), bytes.AsSpan(12, 16), Encoding.UTF8.GetBytes(context));
        return Convert.ToBase64String(bytes);
    }

    public string Decrypt(string ciphertext, string context)
    {
        var bytes = Convert.FromBase64String(ciphertext);
        var message = new byte[bytes.Length - 28];
        using var aes = new AesGcm(encryptionKey, 16);
        aes.Decrypt(bytes.AsSpan(0, 12), bytes.AsSpan(28), bytes.AsSpan(12, 16), message, Encoding.UTF8.GetBytes(context));
        return Encoding.UTF8.GetString(message);
    }
}
