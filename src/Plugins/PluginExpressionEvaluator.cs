using System;
using System.Collections.Generic;
using System.Globalization;

namespace LiteMonitor.src.Plugins
{
    /// <summary>
    /// 安全的插件算术表达式求值器。
    /// 支持 + - * / % ^、括号、一元正负号以及 round/abs/floor/ceil/min/max/pow 函数。
    /// 不执行任何代码或属性访问，仅接受纯数学表达式。
    /// </summary>
    internal static class PluginExpressionEvaluator
    {
        public static bool TryEvaluate(string expression, out double result)
        {
            result = 0;
            if (string.IsNullOrWhiteSpace(expression)) return false;

            try
            {
                var parser = new Parser(expression);
                double value = parser.ParseExpression();
                parser.EnsureEnd();

                if (!double.IsFinite(value)) return false;

                result = value;
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static string FormatResult(double value)
        {
            if (value == 0) value = 0; // 消除 -0
            double rounded = Math.Round(value, 10);
            return rounded.ToString("0.##########", CultureInfo.InvariantCulture);
        }

        private sealed class Parser
        {
            private readonly string _text;
            private int _pos;

            public Parser(string text)
            {
                _text = text;
                _pos = 0;
            }

            public void EnsureEnd()
            {
                SkipWhitespace();
                if (_pos != _text.Length)
                    throw new FormatException("Unexpected trailing characters.");
            }

            public double ParseExpression()
            {
                double value = ParseTerm();

                while (true)
                {
                    if (Match('+')) value += ParseTerm();
                    else if (Match('-')) value -= ParseTerm();
                    else return value;
                }
            }

            private double ParseTerm()
            {
                double value = ParseUnary();

                while (true)
                {
                    if (Match('*'))
                    {
                        value *= ParseUnary();
                    }
                    else if (Match('/'))
                    {
                        double divisor = ParseUnary();
                        if (divisor == 0) throw new DivideByZeroException();
                        value /= divisor;
                    }
                    else if (Match('%'))
                    {
                        double divisor = ParseUnary();
                        if (divisor == 0) throw new DivideByZeroException();
                        value %= divisor;
                    }
                    else
                    {
                        return value;
                    }
                }
            }

            private double ParseUnary()
            {
                if (Match('+')) return ParseUnary();
                if (Match('-')) return -ParseUnary();
                return ParsePower();
            }

            private double ParsePower()
            {
                double value = ParsePrimary();

                // 右结合：2 ^ 3 ^ 2 = 2 ^ (3 ^ 2)
                if (Match('^'))
                {
                    double exponent = ParseUnary();
                    value = Math.Pow(value, exponent);
                }

                return value;
            }

            private double ParsePrimary()
            {
                double? number = TryParseNumber();
                if (number.HasValue) return number.Value;

                if (Match('('))
                {
                    double value = ParseExpression();
                    if (!Match(')')) throw new FormatException("Missing closing parenthesis.");
                    return value;
                }

                SkipWhitespace();
                if (_pos < _text.Length && char.IsLetter(_text[_pos]))
                {
                    return ParseFunction();
                }

                throw new FormatException("Expected a number, variable or function.");
            }

            private double ParseFunction()
            {
                int start = _pos;
                while (_pos < _text.Length && (char.IsLetterOrDigit(_text[_pos]) || _text[_pos] == '_'))
                    _pos++;

                string name = _text.Substring(start, _pos - start).ToLowerInvariant();

                if (!Match('(')) throw new FormatException("Function must be followed by '('.");

                var args = new List<double>();
                if (!Peek(')'))
                {
                    do
                    {
                        args.Add(ParseExpression());
                    }
                    while (Match(','));
                }

                if (!Match(')')) throw new FormatException("Missing closing parenthesis.");
                return CallFunction(name, args);
            }

            private static double CallFunction(string name, List<double> args)
            {
                switch (name)
                {
                    case "round":
                        if (args.Count == 1)
                            return Math.Round(args[0], MidpointRounding.AwayFromZero);
                        if (args.Count == 2)
                        {
                            int digits = (int)Math.Truncate(args[1]);
                            if (digits != args[1] || digits < 0 || digits > 15)
                                throw new FormatException("round digits must be an integer between 0 and 15.");
                            return Math.Round(args[0], digits, MidpointRounding.AwayFromZero);
                        }
                        throw new FormatException("round expects 1 or 2 arguments.");

                    case "abs":
                        RequireArgs(name, args, 1, 1);
                        return Math.Abs(args[0]);

                    case "floor":
                        RequireArgs(name, args, 1, 1);
                        return Math.Floor(args[0]);

                    case "ceil":
                        RequireArgs(name, args, 1, 1);
                        return Math.Ceiling(args[0]);

                    case "min":
                        RequireArgs(name, args, 1, int.MaxValue);
                        {
                            double min = args[0];
                            for (int i = 1; i < args.Count; i++) min = Math.Min(min, args[i]);
                            return min;
                        }

                    case "max":
                        RequireArgs(name, args, 1, int.MaxValue);
                        {
                            double max = args[0];
                            for (int i = 1; i < args.Count; i++) max = Math.Max(max, args[i]);
                            return max;
                        }

                    case "pow":
                        RequireArgs(name, args, 2, 2);
                        return Math.Pow(args[0], args[1]);

                    default:
                        throw new FormatException("Unknown function: " + name);
                }
            }

            private static void RequireArgs(string name, List<double> args, int min, int max)
            {
                if (args.Count < min || args.Count > max)
                    throw new FormatException($"{name} expects {min}" + (min == max ? "" : ".." + max) + " arguments.");
            }

            private double? TryParseNumber()
            {
                SkipWhitespace();
                if (_pos >= _text.Length) return null;

                int start = _pos;
                int digits = 0;

                while (_pos < _text.Length && char.IsDigit(_text[_pos]))
                {
                    _pos++;
                    digits++;
                }

                if (_pos < _text.Length && _text[_pos] == '.')
                {
                    _pos++;
                    while (_pos < _text.Length && char.IsDigit(_text[_pos]))
                    {
                        _pos++;
                        digits++;
                    }
                }

                if (digits == 0)
                {
                    _pos = start;
                    return null;
                }

                // 科学计数法：1e3、2.5E-2
                if (_pos < _text.Length && (_text[_pos] == 'e' || _text[_pos] == 'E'))
                {
                    int expStart = _pos;
                    _pos++;
                    if (_pos < _text.Length && (_text[_pos] == '+' || _text[_pos] == '-')) _pos++;
                    int expDigitsStart = _pos;
                    while (_pos < _text.Length && char.IsDigit(_text[_pos])) _pos++;

                    if (_pos == expDigitsStart) _pos = expStart;
                }

                string token = _text.Substring(start, _pos - start);
                if (!double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
                    throw new FormatException("Invalid number: " + token);

                return value;
            }

            private bool Peek(char c)
            {
                SkipWhitespace();
                return _pos < _text.Length && _text[_pos] == c;
            }

            private bool Match(char c)
            {
                if (!Peek(c)) return false;
                _pos++;
                return true;
            }

            private void SkipWhitespace()
            {
                while (_pos < _text.Length && char.IsWhiteSpace(_text[_pos])) _pos++;
            }
        }
    }
}
