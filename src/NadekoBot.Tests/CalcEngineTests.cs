using System;
using NadekoBot.Common.Calc;
using NUnit.Framework;

namespace NadekoBot.Tests;

public sealed class CalcEngineTests
{
    private static CalcValue Eval(string input)
    {
        var res = CalcEngine.Evaluate(input);
        Assert.That(res.Error.Kind, Is.EqualTo(CalcErrorKind.None), input);
        return res.Value;
    }

    [Test]
    public void Calc_EvaluatesExpressionsAndFormatsResults()
    {
        (string Input, decimal Expected)[] exact =
        [
            ("1+2*3", 7m), ("(1+2)*3", 9m), ("2^3^2", 512m), ("-2^2", -4m), ("2^-1", 0.5m), ("0.1+0.2", 0.3m),
            ("10 mod 3", 1m), ("-7 mod 3", 2m), ("5!", 120m), ("3(4+5)", 27m),
            ("50%", 0.5m), ("230+15%", 264.5m), ("230-10%", 207m), ("15% of 230", 34.5m),
            ("gcd(12,18)", 6m), ("lcm(4,6)", 12m), ("ncr(5,2)", 10m), ("npr(5,2)", 20m),
            ("min(3,1,2)", 1m), ("max(3,1,2)", 3m), ("pow(2,10)", 1024m), ("ceiling(1.2)", 2m),
            ("TRUNCATE(-1.7)", -1m), ("round(2.5)", 3m), ("round(3.14159, 2)", 3.14m), ("2e-1", 0.2m), ("1_000", 1000m),
            ("0xff", 255m), ("0b1010", 10m), ("6 & 3", 2m), ("6 | 3", 7m), ("6 xor 3", 5m), ("1 << 10", 1024m),
            ("-16 >> 2", -4m), ("~0", -1m), ("27!", 10888869450418352160768000000m), ("10%+20%", 0.3m), ("10+10%", 11m),
            ("ncr(98,49)", 25477612258980856902730428600m)
        ];

        foreach (var (input, expected) in exact)
        {
            var v = Eval(input);
            Assert.That(v.IsExact, Is.True, input);
            Assert.That(v.Dec, Is.EqualTo(expected), input);
        }

        (string Input, double Expected)[] approx =
        [
            ("2pi", 2 * Math.PI), ("1/2pi", Math.PI / 2), ("sin(30°)", 0.5), ("sin(30deg)", 0.5), ("sqrt(16)", 4),
            ("log(1000)", 3), ("log(8,2)", 3), ("ln(e)", 1), ("root(-8,3)", -2), ("28!", 304888344611713860501504000000d)
        ];

        foreach (var (input, expected) in approx)
            Assert.That(Eval(input).AsDouble, Is.EqualTo(expected).Within(1e-12).Percent, input);

        Assert.That(Eval("28!").IsExact, Is.False);
        Assert.That(CalcEngine.Evaluate("2pi(1+1)").Echo, Is.EqualTo("2 × pi × (1 + 1)"));
        Assert.That(CalcEngine.Evaluate("1/2pi").Echo, Is.EqualTo("1 / 2 × pi"));

        var third = Eval("1/3");
        Assert.That(CalcFormatter.FormatValue(third, out var rounded), Is.EqualTo("0.333333333333333"));
        Assert.That(rounded, Is.True);
        Assert.That(CalcFormatter.Fraction(third), Is.EqualTo("1/3"));
        Assert.That(CalcFormatter.FormatValue(Eval("27!"), out _), Is.EqualTo("10888869450418352160768000000"));
        Assert.That(CalcFormatter.FormatValue(Eval("2^100"), out _), Is.EqualTo("1.26765060022823 × 10^30"));
        Assert.That(CalcFormatter.FormatValue(Eval("pi*1e12"), out _), Is.EqualTo("3141592653589.79"));

        var masked = CalcEngine.Evaluate("0xff & 0x0f");
        Assert.That(masked.UsesBases, Is.True);
        Assert.That(CalcFormatter.Bases(masked.Value), Is.EqualTo(("0xF", "0b1111")));
    }

    [Test]
    public void Calc_RejectsBadInputWithKindAndPosition()
    {
        (string Input, CalcErrorKind Kind, int Pos)[] cases =
        [
            ("2+*3", CalcErrorKind.Syntax, 2),
            ("2 3", CalcErrorKind.Syntax, 2),
            ("sqrt(-1)", CalcErrorKind.Domain, 0),
            ("1/0", CalcErrorKind.DivideByZero, 1),
            ("foo(1)", CalcErrorKind.UnknownName, 0),
            ("sqrt(1,2)", CalcErrorKind.ArgCount, 0),
            ("1.5!", CalcErrorKind.NotInteger, 3),
            ("171!", CalcErrorKind.TooLarge, 3),
            ("1<<64", CalcErrorKind.Domain, 1),
            ("2k", CalcErrorKind.UnknownName, 1),
            (new string('1', CalcEngine.MAX_LENGTH + 1), CalcErrorKind.TooLong, 0),
            (new string('(', 33) + "1" + new string(')', 33), CalcErrorKind.TooLong, 32)
        ];

        foreach (var (input, kind, pos) in cases)
        {
            var err = CalcEngine.Evaluate(input).Error;
            Assert.That((err.Kind, err.Pos), Is.EqualTo((kind, pos)), input);
        }

        Assert.That(CalcEngine.Evaluate("sqrt(1,2)").Error.Func, Is.EqualTo(CalcFunc.Sqrt));
        Assert.That(CalcFormatter.Marker("2+*`3", 2, 1), Is.EqualTo("```\n2+*'3\n  ^\n```"));
    }

    [Test]
    public void Amount_ReadsTheBalanceOnlyWhenNamed()
    {
        const long balance = 1001;
        (string Input, AmountKind Kind, long Expected)[] valid =
        [
            ("100", AmountKind.Constant, 100), ("0", AmountKind.Constant, 0), ("1.5k", AmountKind.Constant, 1500),
            ("2kk", AmountKind.Constant, 2_000_000), ("2M", AmountKind.Constant, 2_000_000),
            ("1b", AmountKind.Constant, 1_000_000_000),
            ("all", AmountKind.NeedsBalance, 1001), ("allin", AmountKind.NeedsBalance, 1001),
            ("half", AmountKind.NeedsBalance, 500), ("half*2", AmountKind.NeedsBalance, 1001),
            ("50%", AmountKind.NeedsBalance, 500), ("12.5%", AmountKind.NeedsBalance, 125),
            ("all-1k", AmountKind.NeedsBalance, 1), ("min(all,10k)", AmountKind.NeedsBalance, 1001),
            ("50%+1", AmountKind.NeedsBalance, 501), ("10+10%", AmountKind.NeedsBalance, 110),
            ("all-10%", AmountKind.NeedsBalance, 900)
        ];

        foreach (var (input, kind, expected) in valid)
        {
            Assert.That(AmountExpression.Analyze(input), Is.EqualTo(kind), input);
            Assert.That(AmountExpression.TryRead(input, out var direct), Is.EqualTo(kind), input);
            Assert.That(AmountExpression.TryEvaluate(input, balance, out var amount), Is.True, input);
            Assert.That(amount, Is.EqualTo(expected), input);
            if (kind == AmountKind.Constant)
                Assert.That(direct, Is.EqualTo(expected), input);
        }

        string[] notAmounts =
        [
            "max", "2kkk", "2km", "k", "<@123>", "101%", new string('1', AmountExpression.MAX_LENGTH + 1),
            new string('(', 9) + "1" + new string(')', 9)
        ];

        foreach (var input in notAmounts)
            Assert.That(AmountExpression.Analyze(input), Is.EqualTo(AmountKind.Invalid), input);

        foreach (var input in new[] { "-5", "1/0", "1e30", "(all-5k)/2" })
            Assert.That(AmountExpression.TryEvaluate(input, balance, out _), Is.False, input);

        foreach (var input in new[] { "-5", "1/0", "1e30" })
            Assert.That(AmountExpression.TryRead(input, out _), Is.EqualTo(AmountKind.Invalid), input);

        // pi * 10^12 is 3141592653589.79..., and an amount truncates
        Assert.That(AmountExpression.TryEvaluate("all*pi", 1_000_000_000_000, out var big), Is.True);
        Assert.That(big, Is.EqualTo(3_141_592_653_589));
    }
}
