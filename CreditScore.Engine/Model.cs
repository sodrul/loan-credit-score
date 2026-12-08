using System.Text.Json;

namespace CreditScore.Engine;

public sealed record Scorecard(decimal MinAmount, decimal MaxAmount, decimal Step, int Scale,
    Fact[] Facts, Source[] Sources, Gate[] Gates, Category[] Categories, Grade[] Grades);
public sealed record Fact(string Code, string Type, bool Required = true, bool Sensitive = false,
    string? Source = null, string? Path = null, Expr? Expression = null, JsonElement? Default = null);
public sealed record Source(string Code, int TimeoutMs, int Retries, string OnError,
    Dictionary<string, string> Inputs, string? CredentialRef = null);
public sealed record Expr(string Op, Expr[]? Args = null, string? Fact = null, JsonElement? Value = null);
public sealed record Gate(string Code, Expr Condition, string Action, string Message);
public sealed record Category(string Code, int Max, Parameter[] Parameters, CategoryRule[] Rules);
public sealed record CategoryRule(int Below, string Action, decimal? Cap, string Message);
public sealed record Parameter(string Code, string Evaluator, string Fact, int Max, Band[] Bands,
    string? Denominator = null, decimal Multiplier = 1, string? Unit = null, Expr? Applies = null,
    string[]? Values = null);
public sealed record Band(string Code, decimal? Min, decimal? Max, string? Value, int Points);
public sealed record Grade(string Code, int Min, int Max, decimal? Limit, string Decision);
public sealed record GateResult(string Code, bool? Passed, string Action, string Message);
public sealed record ParameterResult(string Code, string? Band, int? Points);
public sealed record CategoryResult(string Code, int Points, int Max, string? Action, decimal? Cap,
    ParameterResult[] Parameters);
public sealed record TrialSummary(int Count, decimal First, decimal Last, decimal Step);
public sealed record Evaluation(string Status, string Decision, int? Score, string? Grade,
    decimal EligibleAmount, string? LimitDriver, string[] ReasonCodes, string[] MissingFacts,
    GateResult[] Gates, CategoryResult[] Categories, TrialSummary Trials)
{
    public string Currency => "BDT";
}
public sealed class ConfigurationException(string message) : Exception(message);
public sealed class MissingFactException(string code) : Exception(code);
