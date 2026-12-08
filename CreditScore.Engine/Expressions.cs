using System.Globalization;
using System.Text.Json;

namespace CreditScore.Engine;

public static class Expressions
{
    private static readonly Dictionary<string, int> Arity = new()
    {
        ["FACT"] = 0, ["VALUE"] = 0, ["IF"] = 3, ["MIN"] = 2, ["MAX"] = 2, ["ABS"] = 1,
        ["FLOOR"] = 1, ["ROUND"] = 2, ["POW"] = 2, ["PMT"] = 3, ["YEARS_SINCE"] = 1,
        ["MONTHS_SINCE"] = 1, ["ADD"] = 2, ["SUB"] = 2, ["MUL"] = 2, ["DIV"] = 2,
        ["EQ"] = 2, ["LT"] = 2, ["LTE"] = 2, ["GT"] = 2, ["GTE"] = 2, ["AND"] = 2,
        ["OR"] = 2, ["NOT"] = 1
    };

    public static IEnumerable<string> Dependencies(Expr expr)
    {
        if (expr is null || expr.Op is null) throw new ConfigurationException("Expression operation is required");
        if (!Arity.TryGetValue(expr.Op, out var count) || count != (expr.Args?.Length ?? 0))
            throw new ConfigurationException($"Invalid expression operation or arity: {expr.Op}");
        if (expr.Op == "FACT") yield return expr.Fact ?? throw new ConfigurationException("Missing fact reference");
        if (expr.Op == "VALUE") _ = Scalar(expr.Value ?? throw new ConfigurationException("Missing literal"));
        foreach (var child in expr.Args ?? [])
            foreach (var dependency in Dependencies(child)) yield return dependency;
    }

    public static object Scalar(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString()!,
        JsonValueKind.Number => value.GetDecimal(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => throw new ConfigurationException("Expected a scalar value")
    };

    public static object Typed(string type, JsonElement value) => type switch
    {
        "NUMBER" when value.ValueKind == JsonValueKind.Number => value.GetDecimal(),
        "NUMBER" when value.ValueKind == JsonValueKind.String &&
            decimal.TryParse(value.GetString(), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var number) => number,
        "BOOLEAN" when value.ValueKind is JsonValueKind.True or JsonValueKind.False => value.GetBoolean(),
        "DATE" when value.ValueKind == JsonValueKind.String &&
            DateOnly.TryParseExact(value.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        "ENUM" or "STRING" when value.ValueKind == JsonValueKind.String => value.GetString()!,
        _ => throw new ConfigurationException($"Invalid {type} fact value")
    };

    public static bool Compatible(string a, string b) => a == b ||
        (a is "STRING" or "ENUM" or "DATE") && (b is "STRING" or "ENUM" or "DATE");

    public static string ResultType(Expr expr, Func<string, string> factType)
    {
        if (expr.Op == "FACT") return factType(expr.Fact!);
        if (expr.Op == "VALUE") return Scalar(expr.Value!.Value) switch
        {
            decimal => "NUMBER", bool => "BOOLEAN", _ => "STRING"
        };
        var args = expr.Args!.Select(child => ResultType(child, factType)).ToArray();
        return expr.Op switch
        {
            "IF" when args[0] == "BOOLEAN" && Compatible(args[1], args[2]) => args[1],
            "AND" or "OR" or "NOT" when args.All(type => type == "BOOLEAN") => "BOOLEAN",
            "EQ" when Compatible(args[0], args[1]) => "BOOLEAN",
            "LT" or "LTE" or "GT" or "GTE" when args.All(type => type == "NUMBER") => "BOOLEAN",
            "YEARS_SINCE" or "MONTHS_SINCE" when args[0] == "DATE" ||
                expr.Args![0] is { Op: "VALUE", Value.ValueKind: JsonValueKind.String } literal &&
                DateOnly.TryParseExact(literal.Value!.Value.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out _) => "NUMBER",
            "MIN" or "MAX" or "ABS" or "FLOOR" or "ROUND" or "POW" or "PMT" or "ADD" or "SUB" or "MUL" or "DIV"
                when args.All(type => type == "NUMBER") => "NUMBER",
            _ => throw new ConfigurationException($"Invalid argument types for {expr.Op}")
        };
    }

    public static object Run(Expr expr, Func<string, object> fact, DateOnly today)
    {
        object Item(int index) => Run(expr.Args![index], fact, today);
        decimal Number(int index) => (decimal)Item(index);
        return expr.Op switch
        {
            "FACT" => fact(expr.Fact!),
            "VALUE" => Scalar(expr.Value!.Value),
            "IF" => (bool)Item(0) ? Item(1) : Item(2),
            "AND" => (bool)Item(0) && (bool)Item(1),
            "OR" => (bool)Item(0) || (bool)Item(1),
            "NOT" => !(bool)Item(0),
            "EQ" => Equals(Item(0), Item(1)),
            "LT" => Number(0) < Number(1),
            "LTE" => Number(0) <= Number(1),
            "GT" => Number(0) > Number(1),
            "GTE" => Number(0) >= Number(1),
            "ADD" => Number(0) + Number(1),
            "SUB" => Number(0) - Number(1),
            "MUL" => Number(0) * Number(1),
            "DIV" => Number(0) / Number(1),
            "MIN" => Math.Min(Number(0), Number(1)),
            "MAX" => Math.Max(Number(0), Number(1)),
            "ABS" => Math.Abs(Number(0)),
            "FLOOR" => Math.Floor(Number(0)),
            "ROUND" => Math.Round(Number(0), checked((int)Number(1)), MidpointRounding.AwayFromZero),
            "POW" => (decimal)Math.Pow((double)Number(0), (double)Number(1)),
            "PMT" => Payment(Number(0), Number(1), Number(2)),
            "YEARS_SINCE" => Duration((string)Item(0), today, "YEARS"),
            "MONTHS_SINCE" => Duration((string)Item(0), today, "MONTHS"),
            _ => throw new ConfigurationException($"Unknown operation {expr.Op}")
        };
    }

    public static decimal Duration(string value, DateOnly today, string? unit)
    {
        var start = DateOnly.ParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var months = (today.Year - start.Year) * 12 + today.Month - start.Month;
        if (start.AddMonths(months) > today) months--;
        return unit == "YEARS" ? Math.Floor(months / 12m) : months;
    }

    private static decimal Payment(decimal rate, decimal periods, decimal principal)
    {
        if (periods <= 0 || rate < 0) throw new ArithmeticException("Invalid payment terms");
        return rate == 0 ? principal / periods
            : principal * rate / (1 - (decimal)Math.Pow(1 + (double)rate, -(double)periods));
    }
}
