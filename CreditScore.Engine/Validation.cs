namespace CreditScore.Engine;

public static class Validation
{
    public static void Check(Scorecard card)
    {
        Require(card.Facts is not null && card.Sources is not null && card.Gates is not null &&
            card.Categories is not null && card.Grades is not null, "Scorecard collections are required");
        Require(card.MinAmount > 0 && card.MaxAmount >= card.MinAmount && card.Step > 0 &&
            (card.MaxAmount - card.MinAmount) % card.Step == 0 &&
            (card.MaxAmount - card.MinAmount) / card.Step <= 10_000, "Invalid eligibility grid");
        var facts = Unique(card.Facts!, x => x.Code);
        var sources = Unique(card.Sources!, x => x.Code);
        var graph = new Dictionary<string, string[]>();
        void CheckFact(string code) => Require(code == "assessed_amount" || facts.ContainsKey(code), $"Unknown fact {code}");
        string[] Dependencies(Expr expression)
        {
            var keys = Expressions.Dependencies(expression).Distinct().ToArray();
            foreach (var key in keys) CheckFact(key);
            return keys.Where(key => key != "assessed_amount").Select(key => $"fact:{key}").ToArray();
        }
        string TypeOf(string code)
        {
            CheckFact(code);
            return code == "assessed_amount" ? "NUMBER" : facts[code].Type;
        }
        string ExpressionType(Expr expression)
        {
            _ = Dependencies(expression);
            return Expressions.ResultType(expression, TypeOf);
        }
        foreach (var fact in facts.Values)
        {
            Require(fact.Code != "assessed_amount" && fact.Type is "NUMBER" or "BOOLEAN" or "DATE" or "ENUM" or "STRING",
                $"Invalid fact {fact.Code}");
            Require(fact.Source is null || sources.ContainsKey(fact.Source), $"Unknown source {fact.Source}");
            Require(fact.Expression is null || fact.Source is null, $"Ambiguous binding for {fact.Code}");
            if (fact.Default is { } value) _ = Expressions.Typed(fact.Type, value);
            if (fact.Expression is not null)
                Require(Expressions.Compatible(fact.Type, ExpressionType(fact.Expression)), $"Expression type differs for {fact.Code}");
            graph.Add($"fact:{fact.Code}", fact.Expression is not null ? Dependencies(fact.Expression)
                : fact.Source is not null ? [$"source:{fact.Source}"] : []);
        }
        foreach (var source in sources.Values)
        {
            Require(source.TimeoutMs is > 0 and <= 60000 && source.Retries is >= 0 and <= 5 &&
                source.OnError is "TREAT_AS_MISSING" or "FAIL_REQUEST", $"Invalid source settings for {source.Code}");
            Require(source.CredentialRef is null || source.CredentialRef.StartsWith("vault://", StringComparison.Ordinal),
                $"Invalid vault reference for {source.Code}");
            Require(source.Inputs is not null, $"Source inputs are required for {source.Code}");
            foreach (var key in source.Inputs!.Values)
                Require(key == "accountNo" || facts.TryGetValue(key, out var fact) && fact.Expression is null,
                    $"Invalid source input {key}");
            graph.Add($"source:{source.Code}", source.Inputs!.Values.Where(key => key != "accountNo")
                .Select(key => $"fact:{key}").ToArray());
        }
        var visiting = new HashSet<string>();
        var visited = new HashSet<string>();
        void Visit(string node)
        {
            if (visited.Contains(node)) return;
            Require(visiting.Add(node), $"Dependency cycle at {node}");
            foreach (var child in graph[node]) Visit(child);
            visiting.Remove(node);
            visited.Add(node);
        }
        foreach (var node in graph.Keys) Visit(node);

        foreach (var gate in Unique(card.Gates!, x => x.Code).Values)
        {
            Require(gate.Condition is not null && ExpressionType(gate.Condition) == "BOOLEAN", $"Gate {gate.Code} requires a boolean condition");
            Require(gate.Action is "DECLINE" or "REFER", $"Invalid action for {gate.Code}");
        }
        Require(card.Scale > 0 && card.Categories!.Sum(c => c.Max) == card.Scale, "Category maximums must add up to score scale");
        foreach (var category in Unique(card.Categories!, x => x.Code).Values)
        {
            Require(category.Rules is not null && category.Parameters is not null, $"Category {category.Code} requires parameters and rules");
            Require(category.Max > 0 && category.Parameters!.Sum(p => p.Max) == category.Max, $"Invalid total for {category.Code}");
            Require(category.Rules!.Select(r => r.Below).Distinct().Count() == category.Rules!.Length,
                $"Duplicate thresholds in {category.Code}");
            foreach (var rule in category.Rules!)
                Require(rule.Below > 0 && rule.Below <= (long)category.Max + 1 &&
                    (rule.Action == "CAP_LIMIT" ? rule.Cap > 0 : rule.Action is "DECLINE" or "REFER"),
                    $"Invalid category rule for {category.Code}");
            foreach (var parameter in Unique(category.Parameters!, x => x.Code).Values)
            {
                var type = TypeOf(parameter.Fact);
                var compatible = parameter.Evaluator switch
                {
                    "RANGE" => type == "NUMBER",
                    "RATIO" => type == "NUMBER" && TypeOf(parameter.Denominator ?? "") == "NUMBER",
                    "DURATION" => type == "DATE" && parameter.Unit is "YEARS" or "MONTHS",
                    "ENUM" => type is "ENUM" or "STRING",
                    "BOOLEAN" => type == "BOOLEAN",
                    _ => false
                };
                Require(compatible, $"Invalid evaluator inputs for {parameter.Code}");
                if (parameter.Applies is not null)
                    Require(ExpressionType(parameter.Applies) == "BOOLEAN", $"Invalid applicability condition for {parameter.Code}");
                Require(parameter.Bands is not null, $"Bands are required for {parameter.Code}");
                var bands = Unique(parameter.Bands!, b => b.Code).Values.ToArray();
                Require(bands.Length > 0 && bands.All(b => b.Points >= 0 && b.Points <= parameter.Max)
                    && bands.Max(b => b.Points) == parameter.Max, $"Invalid points for {parameter.Code}");
                if (parameter.Evaluator is "ENUM" or "BOOLEAN")
                {
                    var expected = parameter.Evaluator == "BOOLEAN" ? ["false", "true"] : parameter.Values ?? [];
                    Require(expected.Length > 0 && expected.Distinct(StringComparer.Ordinal).Count() == expected.Length &&
                        bands.All(b => b.Min is null && b.Max is null) && bands.Length == expected.Length &&
                        bands.Select(b => b.Value).Order(StringComparer.Ordinal).SequenceEqual(expected.Order(StringComparer.Ordinal)),
                        $"Invalid discrete coverage for {parameter.Code}");
                    continue;
                }
                Require(bands.All(b => b.Value is null), $"Numeric bands cannot have enum values for {parameter.Code}");
                var sorted = bands.OrderBy(b => b.Min).ToArray();
                Require(sorted[0].Min is null && sorted[^1].Max is null, $"Uncovered domain for {parameter.Code}");
                for (var i = 0; i < sorted.Length; i++)
                    Require((sorted[i].Min is null || sorted[i].Max is null || sorted[i].Min < sorted[i].Max) &&
                        (i == 0 || sorted[i].Min.HasValue && sorted[i - 1].Max == sorted[i].Min),
                        $"Gap or overlap for {parameter.Code}");
            }
        }
        long next = 0;
        foreach (var grade in Unique(card.Grades!, x => x.Code).Values.OrderBy(g => g.Min))
        {
            Require(grade.Min == next && grade.Max >= grade.Min && grade.Max <= card.Scale &&
                (grade.Decision is "DECLINE" or "REFER" ||
                    grade.Decision is "AUTO_APPROVE" or "AUTO_APPROVE_CRM" && grade.Limit > 0),
                $"Invalid grade coverage or decision at {grade.Code}");
            next = (long)grade.Max + 1;
        }
        Require(next == (long)card.Scale + 1, "Grades must cover the full scale");
    }

    private static Dictionary<string, T> Unique<T>(IEnumerable<T> items, Func<T, string> key)
    {
        var result = new Dictionary<string, T>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            if (item is null) throw new ConfigurationException("Configuration item is required");
            var code = key(item);
            Require(!string.IsNullOrWhiteSpace(code) && code.Length <= 64 &&
                code.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-') && result.TryAdd(code, item),
                $"Duplicate or invalid code {code}");
        }
        return result;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new ConfigurationException(message);
    }
}
