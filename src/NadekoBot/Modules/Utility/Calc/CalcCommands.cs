using System.Text;
using NadekoBot.Common.Calc;

namespace NadekoBot.Modules.Utility;

public partial class Utility
{
    [Group]
    public partial class CalcCommands : NadekoModule
    {
        private const int MAX_ECHO_LENGTH = 1000;

        [Cmd]
        public async Task Calculate([Leftover] string expression)
        {
            var input = expression.Trim();
            var res = CalcEngine.Evaluate(input);
            if (res.Error.IsError)
            {
                await Response().Error(GetErrorText(input, res.Error)).SendAsync();
                return;
            }

            var sb = new StringBuilder(Format.Bold(CalcFormatter.FormatValue(res.Value, out _)));
            if (CalcFormatter.Fraction(res.Value) is { } fraction)
                sb.Append("\n= ").Append(fraction);

            if (res.UsesBases && CalcFormatter.Bases(res.Value) is { } bases)
                sb.Append("\n= ").Append(bases.Hex).Append("\n= ").Append(bases.Bin);

            var echo = res.Echo ?? input;
            if (echo.Length > MAX_ECHO_LENGTH)
                echo = echo[..MAX_ECHO_LENGTH] + "...";

            var embed = CreateEmbed()
                        .WithOkColor()
                        .AddField(GetText(strs.calc_input), Format.Code(echo))
                        .AddField(GetText(strs.result), sb.ToString());

            await Response().Embed(embed).SendAsync();
        }

        private string GetErrorText(string input, CalcError err)
        {
            var name = err.Len > 0 && err.Pos + err.Len <= input.Length
                ? Format.Code(input.Substring(err.Pos, err.Len))
                : string.Empty;

            var msg = err.Kind switch
            {
                CalcErrorKind.Syntax => GetText(strs.calc_err_syntax),
                CalcErrorKind.UnknownName => GetText(strs.calc_err_unknown_name(name, Format.Code(prefix + "calcops"))),
                CalcErrorKind.ArgCount => GetText(strs.calc_err_arg_count(name,
                    Format.Code(CalcFunctions.Get(err.Func).Signature))),
                CalcErrorKind.DivideByZero => GetText(strs.calc_err_div_zero),
                CalcErrorKind.Domain => GetText(strs.calc_err_domain(name)),
                CalcErrorKind.TooLarge => GetText(strs.calc_err_too_large),
                CalcErrorKind.NotInteger => GetText(strs.calc_err_not_integer(name)),
                _ => GetText(strs.calc_err_too_long(CalcEngine.MAX_LENGTH, CalcEngine.MAX_DEPTH))
            };

            // an input over the length limit is not shown again
            if (input.Length > CalcEngine.MAX_LENGTH)
                return msg;

            return msg + "\n" + CalcFormatter.Marker(input, err.Pos, err.Len);
        }

        [Cmd]
        public async Task CalcOps()
        {
            var embed = CreateEmbed()
                        .WithOkColor()
                        .WithTitle(GetText(strs.calcops(prefix)))
                        .AddField(GetText(strs.calcops_operators), CalcFunctions.OPERATOR_LIST)
                        .AddField(GetText(strs.calcops_constants), CalcFunctions.CONSTANT_LIST)
                        .AddField(GetText(strs.calcops_functions), CalcFunctions.FunctionList);

            await Response().Embed(embed).SendAsync();
        }
    }
}
