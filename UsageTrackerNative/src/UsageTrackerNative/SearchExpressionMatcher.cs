using System;
using System.Linq;

namespace UsageTrackerNative;

public static class SearchExpressionMatcher
{
    // 运算符：+ 或（兼容旧 |）、* 与（兼容旧 &）、- 差集（a-b 表示命中 a 且不命中 b）、! 非、() 分组；
    // 同时接受全角 ＋－＊（），方便中文输入法直接录入。
    private static readonly char[] OperatorChars =
        ['+', '＋', '*', '＊', '-', '－', '|', '&', '!', '！', '(', ')', '（', '）'];

    public static bool IsMatch(string? expression, Func<string, bool> matchesTerm)
    {
        if (string.IsNullOrWhiteSpace(expression))
        {
            return true;
        }

        var parser = new Parser(expression, matchesTerm);
        return parser.Parse();
    }

    public static int GetTermCount(string? expression)
    {
        if (string.IsNullOrWhiteSpace(expression))
        {
            return 0;
        }

        return expression
            .Split(OperatorChars, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Count(term => !string.IsNullOrWhiteSpace(term));
    }

    public static bool IsCompoundExpression(string? expression)
    {
        return GetTermCount(expression) > 1;
    }

    public static string? ResolveSubjectByKeywordRules(
        IEnumerable<SubjectDefinition> definitions,
        IReadOnlyDictionary<string, List<string>> keywordRules,
        string processName,
        string windowTitle)
        => ResolveKeywordRule(definitions, keywordRules, processName, windowTitle)?.Subject;

    // 与 ResolveSubjectByKeywordRules 同一套排序规则，但额外返回获胜规则的原文
    //（仅去除首尾空白，+、*、-、() 等逻辑连接符原样保留），供界面展示“命中了哪条关键词”。
    public static KeywordRuleHit? ResolveKeywordRule(
        IEnumerable<SubjectDefinition> definitions,
        IReadOnlyDictionary<string, List<string>> keywordRules,
        string processName,
        string windowTitle)
    {
        var matches = new List<SubjectKeywordRuleMatch>();
        var order = 0;
        var title = NormalizeTitle(windowTitle);

        foreach (var definition in definitions)
        {
            foreach (var directChild in definition.Children)
            {
                AddMatchingRules(matches, directChild, keywordRules, processName, title, order++);
            }

            foreach (var parent in definition.Parents)
            {
                foreach (var child in parent.Children)
                {
                    AddMatchingRules(matches, child, keywordRules, processName, title, order++);
                }

                AddMatchingRules(matches, parent.Name, keywordRules, processName, title, order++);
            }

            AddMatchingRules(matches, definition.Name, keywordRules, processName, title, order++);
        }

        var winner = matches
            .OrderByDescending(match => match.MatchedTextLength)
            .ThenByDescending(match => match.MatchedTermMaxLength)
            .ThenByDescending(match => match.TermCount)
            .ThenByDescending(match => match.ExpressionLength)
            .ThenBy(match => match.SubjectOrder)
            .ThenBy(match => match.RuleOrder)
            .FirstOrDefault();

        return winner is null ? null : new KeywordRuleHit(winner.Subject, winner.Rule);
    }

    // 命中词项的最大字面长度：多个关键词都命中时，覆盖文本越长越精准。
    // 例：标题"计算机专项知识"，单词"计算机专项知识"(7) 应胜过"计算机"(3)，
    // 也应胜过复合短词"计算机*学习"(命中词项最大仅 3/2)。
    // 否定词无需特判：它若出现在文本中整条规则就不命中；不出现时 Contains 自然为 false。
    private static int GetLongestMatchedTermLength(string expression, params string[] domains)
    {
        var terms = expression.Split(OperatorChars, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var best = 0;
        foreach (var term in terms)
        {
            if (term.Length <= best)
            {
                continue;
            }
            foreach (var domain in domains)
            {
                if (domain.Contains(term, StringComparison.OrdinalIgnoreCase))
                {
                    best = term.Length;
                    break;
                }
            }
        }
        return best;
    }

    private static int GetMatchedTextLength(string expression, params string[] domains)
    {
        var terms = expression.Split(OperatorChars, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var matchedLength = terms
            .Where(term => domains.Any(domain => domain.Contains(term, StringComparison.OrdinalIgnoreCase)))
            .Sum(term => term.Length);
        var hasAnd = expression.Any(value => value is '*' or '＊' or '&');
        return hasAnd
            ? matchedLength
            : terms.Where(term => domains.Any(domain => domain.Contains(term, StringComparison.OrdinalIgnoreCase)))
                .Select(term => term.Length)
                .DefaultIfEmpty()
                .Max();
    }

    private static void AddMatchingRules(
        List<SubjectKeywordRuleMatch> matches,
        string subject,
        IReadOnlyDictionary<string, List<string>> keywordRules,
        string processName,
        string windowTitle,
        int subjectOrder)
    {
        if (!keywordRules.TryGetValue(subject, out var rules))
        {
            return;
        }

        for (var ruleOrder = 0; ruleOrder < rules.Count; ruleOrder++)
        {
            var rule = rules[ruleOrder];
            if (string.IsNullOrWhiteSpace(rule))
            {
                continue;
            }

            if (!IsMatch(rule, term => processName.Contains(term, StringComparison.OrdinalIgnoreCase)
                || windowTitle.Contains(term, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var matchedTermMaxLength = GetLongestMatchedTermLength(rule, processName, windowTitle);
            var matchedTextLength = GetMatchedTextLength(rule, processName, windowTitle);
            matches.Add(new SubjectKeywordRuleMatch(subject, subjectOrder, ruleOrder, GetTermCount(rule), rule.Trim().Length, matchedTextLength, matchedTermMaxLength, rule.Trim()));
        }
    }

    private static string NormalizeTitle(string windowTitle)
    {
        return (windowTitle ?? string.Empty)
            .Replace("\u200B", string.Empty, StringComparison.Ordinal)
            .Replace("\u200C", string.Empty, StringComparison.Ordinal)
            .Replace("\u200D", string.Empty, StringComparison.Ordinal)
            .Replace("\uFEFF", string.Empty, StringComparison.Ordinal)
            .Trim();
    }

    private sealed record SubjectKeywordRuleMatch(string Subject, int SubjectOrder, int RuleOrder, int TermCount, int ExpressionLength, int MatchedTextLength, int MatchedTermMaxLength, string Rule);

    public sealed record KeywordRuleHit(string Subject, string Rule);

    // 关键词规则命中结果：Subject 为归属分类，Rule 为用户配置的规则原文（连接符原样保留）。
    private sealed class Parser
    {
        private readonly string _text;
        private readonly Func<string, bool> _matchesTerm;
        private int _position;

        public Parser(string text, Func<string, bool> matchesTerm)
        {
            _text = text;
            _matchesTerm = matchesTerm;
        }

        public bool Parse()
        {
            SkipWhiteSpace();
            if (IsEnd)
            {
                return true;
            }

            var result = ParseOr();
            SkipWhiteSpace();
            return result && IsEnd;
        }

        // +（或，优先级最低）
        private bool ParseOr()
        {
            var result = ParseDifference();
            while (true)
            {
                SkipWhiteSpace();
                if (!IsOrOperator(Current))
                {
                    return result;
                }

                _position++;
                result = ParseDifference() || result;
            }
        }

        // -（差集，左结合）：a-b 等价于 a 且非 b；a-b-c 等价于 a 且非 b 且非 c
        private bool ParseDifference()
        {
            var result = ParseAnd();
            while (true)
            {
                SkipWhiteSpace();
                if (!IsMinusOperator(Current))
                {
                    return result;
                }

                _position++;
                var excluded = ParseAnd();
                result = result && !excluded;
            }
        }

        // *（与，优先级最高的二元运算）
        private bool ParseAnd()
        {
            var result = ParseNot();
            while (true)
            {
                SkipWhiteSpace();
                if (!IsAndOperator(Current))
                {
                    return result;
                }

                _position++;
                result = ParseNot() && result;
            }
        }

        private bool ParseNot()
        {
            SkipWhiteSpace();
            var negate = false;
            while (CurrentIs('!') || CurrentIs('！'))
            {
                negate = !negate;
                _position++;
                SkipWhiteSpace();
            }

            var value = ParsePrimary();
            return negate ? !value : value;
        }

        private bool ParsePrimary()
        {
            SkipWhiteSpace();
            if (CurrentIs('(') || CurrentIs('（'))
            {
                _position++;
                var value = ParseOr();
                SkipWhiteSpace();
                if (CurrentIs(')') || CurrentIs('）'))
                {
                    _position++;
                }

                return value;
            }

            var term = ReadTerm();
            return !string.IsNullOrWhiteSpace(term) && _matchesTerm(term.Trim());
        }

        private string ReadTerm()
        {
            var start = _position;
            while (!IsEnd && !IsOperator(Current))
            {
                _position++;
            }

            return _text[start.._position];
        }

        private void SkipWhiteSpace()
        {
            while (!IsEnd && char.IsWhiteSpace(Current))
            {
                _position++;
            }
        }

        private bool CurrentIs(char value) => !IsEnd && Current == value;

        private bool IsEnd => _position >= _text.Length;

        private char Current => IsEnd ? '\0' : _text[_position];

        private static bool IsOperator(char value) => OperatorChars.Contains(value);

        private static bool IsOrOperator(char value) => value is '+' or '＋' or '|';

        private static bool IsAndOperator(char value) => value is '*' or '＊' or '&';

        private static bool IsMinusOperator(char value) => value is '-' or '－';
    }
}
