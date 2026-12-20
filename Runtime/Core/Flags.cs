#nullable enable
// Flags ruleset v2, evaluated locally; mirrors engine/crates/experiment and the other SDKs.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Bivrotha.Unity
{
    public sealed class FlagVariant
    {
        public string Key = "";
        public double Weight;
        public object? Value;
    }

    /// <summary>Attr: audience, environment, subject or trait.&lt;name&gt;.</summary>
    public sealed class FlagCondition
    {
        public string Attr = "";
        public string Op = "";
        public object? Value;
    }

    public sealed class FlagRule
    {
        public List<FlagCondition> Conditions = new List<FlagCondition>();
        public string? Variant;
        public double? RolloutPct;
    }

    public sealed class Flag
    {
        public string Key = "";
        public bool Enabled;
        public string DefaultVariant = "control";
        public List<FlagVariant> Variants = new List<FlagVariant>();
        public string? Audience;
        public double? RolloutPct;
        public List<FlagRule> Rules = new List<FlagRule>();
        public List<string> Environments = new List<string>();
        public string? StartAt, EndAt;
        /// <summary>AJ-83: raised each time an experiment on the flag starts or resumes; part of the exposure memory's key.</summary>
        public long Epoch;
    }

    public sealed class FlagContext
    {
        public string Subject = "";
        public bool Personalization = true;
        public IList<string> Segments = new List<string>();
        public IDictionary<string, object?> Traits = new Dictionary<string, object?>();
        public string? Environment;
        /// <summary>Unix ms for the schedule check; null skips it.</summary>
        public long? Now;
    }

    /// <summary>Exposure is true only for a random assignment ($exposure due).</summary>
    public readonly struct FlagDecision
    {
        public readonly string Variant;
        public readonly object? Value;
        public readonly bool Exposure;
        public FlagDecision(string v, object? value, bool exposure)
        {
            Variant = v; Value = value; Exposure = exposure;
        }
    }

    public static class Flags
    {
        /// <summary>FNV-1a 64 over salt, flag, subject (each + 0xff); top 53 bits.</summary>
        public static double Bucket(string salt, string flag, string subject)
        {
            ulong h = 0xcbf29ce484222325UL;
            foreach (var p in new[] { salt, flag, subject })
            {
                foreach (var b in Encoding.UTF8.GetBytes(p))
                    h = unchecked((h ^ b) * 0x100000001b3UL);
                h = unchecked((h ^ 0xff) * 0x100000001b3UL);
            }
            return (h >> 11) / (double)(1UL << 53);
        }

        static long? Ms(string? s) =>
            !string.IsNullOrEmpty(s) && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var t) ? t.ToUnixTimeMilliseconds() : (long?)null;

        static bool Num(object? x, out double d)
        {
            switch (x)
            {
                case double v: d = v; return true;
                case int v: d = v; return true;
                case long v: d = v; return true;
                case float v: d = v; return true;
                case decimal v: d = (double)v; return true;
                default: d = 0; return false;
            }
        }

        static bool Same(object? a, object? b) =>
            Num(a, out var x) && Num(b, out var y) ? x == y : Equals(a, b);

        static IEnumerable<object?> Items(object? v) =>
            v is IEnumerable<object?> l && !(v is string) ? l
            : v is IEnumerable<string> s ? s.Cast<object?>() : new[] { v };

        /// <summary>One condition; a missing attribute only satisfies negatives.</summary>
        public static bool Matches(FlagCondition c, FlagContext ctx)
        {
            object? actual = c.Attr == "audience" ? ctx.Segments
                : c.Attr == "environment" ? ctx.Environment
                : c.Attr == "subject" ? ctx.Subject
                : c.Attr.StartsWith("trait.", StringComparison.Ordinal)
                    && ctx.Traits.TryGetValue(c.Attr.Substring(6), out var t) ? t
                : null;
            var list = Items(c.Value).ToList();
            bool AnyIn(object? a) => Items(a).Any(x => list.Any(y => Same(x, y)));
            int? Cmp(object? a)
            {
                if (Num(a, out var x) && Num(c.Value, out var y)) return x.CompareTo(y);
                if (a is string s && c.Value is string w) return string.CompareOrdinal(s, w);
                return null;
            }
            switch (c.Op)
            {
                case "exists": case "known": return actual != null;
                case "not_exists": case "unknown": return actual == null;
                case "not_in": case "neq": return actual == null || !AnyIn(actual);
            }
            if (actual == null) return false;
            switch (c.Op)
            {
                case "in": case "eq": return AnyIn(actual);
                case "gt": return Cmp(actual) is int g && g > 0;
                case "gte": return Cmp(actual) is int ge && ge >= 0;
                case "lt": return Cmp(actual) is int l && l < 0;
                case "lte": return Cmp(actual) is int le && le <= 0;
                case "contains":
                    if (actual is string str) return c.Value is string sub && str.Contains(sub);
                    return !(actual is string) && Items(actual).Any(x => Same(x, c.Value));
                default: return false;
            }
        }

        public static FlagDecision Evaluate(Flag f, FlagContext ctx)
        {
            FlagDecision Decide(string k, bool exp) =>
                new FlagDecision(k, f.Variants.FirstOrDefault(v => v.Key == k)?.Value ?? k, exp);
            var def = Decide(f.DefaultVariant, false);
            var total = f.Variants.Sum(v => v.Weight);
            if (!ctx.Personalization || !f.Enabled || total == 0) return def;
            if (ctx.Subject.Length == 0) return def;
            var env = ctx.Environment ?? "";
            if (f.Environments.Count > 0 && !f.Environments.Contains(env)) return def;
            if (ctx.Now is long now)
            {
                var start = Ms(f.StartAt);
                var end = Ms(f.EndAt);
                if ((start != null && now < start) || (end != null && now >= end)) return def;
            }
            FlagDecision Split(double pct)
            {
                var cap = Math.Max(0, Math.Min(100, pct));
                if (Bucket("rollout", f.Key, ctx.Subject) * 100 >= cap) return def;
                var at = Bucket("variant", f.Key, ctx.Subject) * total;
                foreach (var v in f.Variants)
                {
                    if (at < v.Weight) return Decide(v.Key, true);
                    at -= v.Weight;
                }
                return def;
            }
            foreach (var r in f.Rules)
                if (r.Conditions.All(x => Matches(x, ctx)))
                    return r.Variant != null
                        ? Decide(r.Variant, false) : Split(r.RolloutPct ?? 100);
            var aud = f.Audience;
            if (!string.IsNullOrEmpty(aud) && !ctx.Segments.Contains(aud!)) return def;
            return Split(f.RolloutPct ?? 100);
        }

        /// <summary>The GET /v1/flags document: (environment, flags by key).</summary>
        public static (string? Environment, Dictionary<string, Flag> Flags) ParseDoc(string body)
        {
            var doc = JsonReader.Parse(body) as Dictionary<string, object?>;
            var outp = new Dictionary<string, Flag>();
            if (doc == null) return (null, outp);
            foreach (var x in L(G(doc, "flags")))
            {
                if (!(x is Dictionary<string, object?> m) || !(G(m, "key") is string key)) continue;
                outp[key] = new Flag
                {
                    Key = key,
                    Enabled = G(m, "enabled") is true,
                    DefaultVariant = G(m, "default_variant") as string ?? "control",
                    Variants = L(G(m, "variants")).OfType<Dictionary<string, object?>>()
                        .Where(v => G(v, "key") is string)
                        .Select(v => new FlagVariant
                        {
                            Key = (string)G(v, "key")!, Weight = G(v, "weight") as double? ?? 0,
                            Value = G(v, "value"),
                        }).ToList(),
                    Audience = G(m, "audience") as string,
                    RolloutPct = G(m, "rollout_pct") as double?,
                    Rules = L(G(m, "rules")).OfType<Dictionary<string, object?>>()
                        .Select(r => new FlagRule
                    {
                        Conditions = L(G(r, "conditions")).OfType<Dictionary<string, object?>>()
                            .Select(c => new FlagCondition
                            {
                                Attr = G(c, "attr") as string ?? "",
                                Op = G(c, "op") as string ?? "",
                                Value = G(c, "value"),
                            }).ToList(),
                        Variant = G(r, "variant") as string,
                        RolloutPct = G(r, "rollout_pct") as double?,
                    }).ToList(),
                    Environments = L(G(m, "environments")).OfType<string>().ToList(),
                    StartAt = G(m, "start_at") as string,
                    EndAt = G(m, "end_at") as string,
                    Epoch = G(m, "epoch") is double ep ? (long)ep : 0L,
                };
            }
            return (G(doc, "environment") as string, outp);
        }

        static object? G(Dictionary<string, object?> m, string k) =>
            m.TryGetValue(k, out var v) ? v : null;
        static List<object?> L(object? v) => v as List<object?> ?? new List<object?>();
    }

    /// <summary>Minimal JSON reader (numbers as double).</summary>
    public static class JsonReader
    {
        public static object? Parse(string src) { var i = 0; return Value(src, ref i); }

        static void Ws(string s, ref int i) { while (i < s.Length && char.IsWhiteSpace(s[i])) i++; }

        static string Str(string s, ref int i)
        {
            var sb = new StringBuilder();
            i++;
            while (s[i] != '"')
            {
                if (s[i] == '\\')
                {
                    i++;
                    switch (s[i])
                    {
                        case 'n': sb.Append('\n'); break;
                        case 't': sb.Append('\t'); break;
                        case 'r': sb.Append('\r'); break;
                        case 'b': sb.Append('\b'); break;
                        case 'f': sb.Append('\f'); break;
                        case 'u':
                            var hex = s.Substring(i + 1, 4);
                            sb.Append((char)int.Parse(hex, NumberStyles.HexNumber));
                            i += 4;
                            break;
                        default: sb.Append(s[i]); break;
                    }
                }
                else sb.Append(s[i]);
                i++;
            }
            i++;
            return sb.ToString();
        }

        static object? Value(string s, ref int i)
        {
            Ws(s, ref i);
            switch (s[i])
            {
                case '{':
                {
                    i++;
                    var m = new Dictionary<string, object?>();
                    Ws(s, ref i);
                    if (s[i] == '}') { i++; return m; }
                    while (true)
                    {
                        Ws(s, ref i);
                        var k = Str(s, ref i);
                        Ws(s, ref i);
                        i++; // ':'
                        m[k] = Value(s, ref i);
                        Ws(s, ref i);
                        if (s[i++] == '}') return m;
                    }
                }
                case '[':
                {
                    i++;
                    var l = new List<object?>();
                    Ws(s, ref i);
                    if (s[i] == ']') { i++; return l; }
                    while (true)
                    {
                        l.Add(Value(s, ref i));
                        Ws(s, ref i);
                        if (s[i++] == ']') return l;
                    }
                }
                case '"': return Str(s, ref i);
                default:
                {
                    var j = i;
                    while (i < s.Length && ",}] \n\r\t".IndexOf(s[i]) < 0) i++;
                    var t = s.Substring(j, i - j);
                    if (t == "true") return true;
                    if (t == "false") return false;
                    if (t == "null") return null;
                    return double.Parse(t, NumberStyles.Float, CultureInfo.InvariantCulture);
                }
            }
        }
    }
}
