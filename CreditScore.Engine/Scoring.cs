using System.Text.Json;

namespace CreditScore.Engine;

public static class Scoring
{
    public static Evaluation Evaluate(Scorecard card, IReadOnlyDictionary<string, JsonElement> inputs,
        DateTimeOffset timestamp)
    {
        Evaluation? bestFailure = null;
        Evaluation? previous = null;
        var examined = 0;
        var today = DateOnly.FromDateTime(timestamp.UtcDateTime);
        for (var amount = card.MaxAmount; amount >= card.MinAmount; amount -= card.Step)
        {
            var trial = EvaluateTrial(card, inputs, today, amount,
                new(++examined, card.MaxAmount, amount, card.Step));
            if (trial.EligibleAmount > 0)
            {
                if (previous is not null && trial.LimitDriver == "ELIGIBILITY_GRID")
                    return trial with { LimitDriver = previous.LimitDriver ??
                        (previous.ReasonCodes.FirstOrDefault() is { } code ? $"TRIAL_RULE:{code}" : trial.LimitDriver) };
                return trial;
            }
            previous = trial;
            if (bestFailure is null || Priority(trial) > Priority(bestFailure)) bestFailure = trial;
        }
        return bestFailure! with { Trials = new(examined, card.MaxAmount, card.MinAmount, card.Step) };
    }

    private static int Priority(Evaluation result) => result.Status switch
    {
        "INCOMPLETE" => 3, "REFERRED" => 2, "NOT_ELIGIBLE" => 1, _ => 0
    };

    private static Evaluation EvaluateTrial(Scorecard card, IReadOnlyDictionary<string, JsonElement> inputs,
        DateOnly today, decimal amount, TrialSummary summary)
    {
        var definitions = card.Facts.ToDictionary(x => x.Code, StringComparer.Ordinal);
        var values = new Dictionary<string, object>(StringComparer.Ordinal) { ["assessed_amount"] = amount };
        var missing = new SortedSet<string>(StringComparer.Ordinal);
        object Read(string code)
        {
            if (values.TryGetValue(code, out var value)) return value;
            var definition = definitions[code];
            if (definition.Expression is not null)
                value = Expressions.Typed(definition.Type,
                    JsonSerializer.SerializeToElement(Expressions.Run(definition.Expression, Read, today)));
            else if (inputs.TryGetValue(code, out var raw) && raw.ValueKind != JsonValueKind.Null)
                value = Expressions.Typed(definition.Type, raw);
            else if (definition.Default is { } fallback)
                value = Expressions.Typed(definition.Type, fallback);
            else throw new MissingFactException(code);
            values.Add(code, value);
            return value;
        }

        T? Try<T>(string code, Func<T> run) where T : struct
        {
            try { return run(); }
            catch (MissingFactException ex) { missing.Add(ex.Message); }
            catch (Exception ex) when (ex is ArithmeticException or ConfigurationException or InvalidCastException)
            { missing.Add(code); }
            return null;
        }

        foreach (var fact in card.Facts.Where(f => f.Required))
            Try(fact.Code, () => Read(fact.Code) is not null);

        var gates = card.Gates.Select(g => new GateResult(g.Code,
            Try(g.Code, () => (bool)Expressions.Run(g.Condition, Read, today)), g.Action, g.Message)).ToArray();
        var reasons = gates.Where(g => g.Passed == false).Select(g => g.Code).ToList();
        if (missing.Count > 0) return Finish("INCOMPLETE", "NONE");
        if (gates.Any(g => g.Passed == false && g.Action == "DECLINE")) return Finish("DECLINED", "DECLINE");
        if (gates.Any(g => g.Passed == false && g.Action == "REFER")) return Finish("REFERRED", "REFER");

        var categories = card.Categories.Select(category =>
        {
            var lines = category.Parameters.Select(p =>
            {
                Band? matched = null;
                var points = Try(p.Fact, () =>
                {
                    if (p.Applies is not null && !(bool)Expressions.Run(p.Applies, Read, today)) return 0;
                    var raw = Read(p.Fact);
                    object value = p.Evaluator switch
                    {
                        "RATIO" => (decimal)raw / (decimal)Read(p.Denominator!) * p.Multiplier,
                        "DURATION" => Expressions.Duration((string)raw, today, p.Unit),
                        _ => raw
                    };
                    matched = p.Bands.SingleOrDefault(b => value is decimal numeric
                        ? (b.Min is null || numeric >= b.Min) && (b.Max is null || numeric < b.Max)
                        : string.Equals(b.Value, value is bool flag ? (flag ? "true" : "false") : (string)value,
                            StringComparison.Ordinal));
                    return matched?.Points ?? throw new MissingFactException(p.Fact);
                });
                return new ParameterResult(p.Code, matched?.Code, points);
            }).ToArray();
            var points = lines.Sum(line => line.Points ?? 0);
            var rule = category.Rules.OrderBy(r => r.Below).FirstOrDefault(r => points < r.Below);
            return new CategoryResult(category.Code, points, category.Max, rule?.Action, rule?.Cap, lines);
        }).ToArray();

        if (missing.Count > 0) return Finish("INCOMPLETE", "NONE", categories: categories);
        var score = categories.Sum(x => x.Points);
        var grade = card.Grades.Single(g => score >= g.Min && score <= g.Max);
        reasons.AddRange(categories.Where(c => c.Action is not null).Select(c => $"{c.Action}:{c.Code}"));
        if (categories.Any(c => c.Action == "DECLINE") || grade.Decision == "DECLINE")
        {
            if (grade.Decision == "DECLINE") reasons.Add($"GRADE:{grade.Code}");
            return Finish("DECLINED", "DECLINE", score, grade.Code, categories);
        }
        if (categories.Any(c => c.Action == "REFER") || grade.Decision == "REFER")
        {
            if (grade.Decision == "REFER") reasons.Add($"GRADE:{grade.Code}");
            return Finish("REFERRED", "REFER", score, grade.Code, categories);
        }
        var limit = grade.Limit!.Value;
        var driver = $"GRADE_LIMIT:{grade.Code}";
        foreach (var cap in categories.Where(c => c.Action == "CAP_LIMIT" && c.Cap.HasValue))
        {
            if (cap.Cap >= limit) continue;
            limit = cap.Cap!.Value;
            driver = $"CATEGORY_CAP:{cap.Code}";
        }
        if (amount > limit)
        {
            reasons.Add("TRIAL_EXCEEDS_LIMIT");
            return Finish("NOT_ELIGIBLE", "NONE", score, grade.Code, categories, driver);
        }
        return Finish("COMPLETED", grade.Decision, score, grade.Code, categories,
            amount == card.MaxAmount && amount < limit ? "ELIG_MAX_AMOUNT"
            : amount < card.MaxAmount && limit >= amount + card.Step ? "ELIGIBILITY_GRID" : driver, amount);

        Evaluation Finish(string status, string decision, int? score = null, string? grade = null,
            CategoryResult[]? categories = null, string? driver = null, decimal offer = 0) =>
            new(status, decision, score, grade, offer, driver, [.. reasons], [.. missing], gates,
                categories ?? [], summary);
    }
}
