using System;
using System.Globalization;
using Newtonsoft.Json.Linq;

namespace EplanMcp.Worker
{
    /// <summary>
    /// 业务参数读取工具。参数名以 snake_case 为准，同时容忍 camelCase 别名，
    /// 避免 Server/调用方命名差异导致无谓失败。缺必填参数抛 VALIDATION_ERROR。
    /// </summary>
    public sealed class Params
    {
        private readonly JObject _obj;

        public Params(JObject obj)
        {
            _obj = obj ?? new JObject();
        }

        public JObject Raw { get { return _obj; } }

        private JToken Find(string[] names)
        {
            foreach (var name in names)
            {
                JToken t;
                if (_obj.TryGetValue(name, out t) && t != null && t.Type != JTokenType.Null)
                    return t;
            }
            return null;
        }

        public bool Has(params string[] names)
        {
            return Find(names) != null;
        }

        public string GetString(params string[] names)
        {
            var t = Find(names);
            if (t == null) return null;
            if (t.Type == JTokenType.String) return t.Value<string>();
            return t.ToString();
        }

        public string RequireString(string field, params string[] names)
        {
            var v = GetString(names);
            if (string.IsNullOrWhiteSpace(v))
                throw WorkerException.Validation(field + " 不能为空。",
                    new JObject { ["field"] = field });
            return v.Trim();
        }

        public double GetDouble(double fallback, params string[] names)
        {
            var t = Find(names);
            if (t == null) return fallback;
            double d;
            if (t.Type == JTokenType.Float || t.Type == JTokenType.Integer)
                return t.Value<double>();
            if (double.TryParse(t.ToString(), NumberStyles.Float,
                    CultureInfo.InvariantCulture, out d))
                return d;
            throw WorkerException.Validation(
                "参数 " + names[0] + " 不是数字：" + t,
                new JObject { ["field"] = names[0] });
        }

        public int GetInt(int fallback, params string[] names)
        {
            var t = Find(names);
            if (t == null) return fallback;
            long l;
            if (t.Type == JTokenType.Integer) return (int)t.Value<long>();
            if (t.Type == JTokenType.Float) return (int)Math.Round(t.Value<double>());
            if (long.TryParse(t.ToString(), NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out l))
                return (int)l;
            throw WorkerException.Validation(
                "参数 " + names[0] + " 不是整数：" + t,
                new JObject { ["field"] = names[0] });
        }

        public bool GetBool(bool fallback, params string[] names)
        {
            var t = Find(names);
            if (t == null) return fallback;
            if (t.Type == JTokenType.Boolean) return t.Value<bool>();
            var s = t.ToString().Trim();
            if (s == "1" || string.Equals(s, "true", StringComparison.OrdinalIgnoreCase)) return true;
            if (s == "0" || string.Equals(s, "false", StringComparison.OrdinalIgnoreCase)) return false;
            throw WorkerException.Validation(
                "参数 " + names[0] + " 不是布尔值：" + t,
                new JObject { ["field"] = names[0] });
        }

        /// <summary>
        /// 读取对象型参数：既接受 JSON 对象，也接受 JSON 字符串
        /// （如 properties_json / values_json / parameters_json）。
        /// 不存在返回 null；格式错误抛 VALIDATION_ERROR。
        /// </summary>
        public JObject GetObject(params string[] names)
        {
            var t = Find(names);
            if (t == null) return null;
            if (t.Type == JTokenType.Object) return (JObject)t;
            if (t.Type == JTokenType.String)
            {
                var s = t.Value<string>();
                if (string.IsNullOrWhiteSpace(s)) return new JObject();
                try
                {
                    return JObject.Parse(s);
                }
                catch (Exception ex)
                {
                    throw WorkerException.Validation(
                        "参数 " + names[0] + " 不是合法 JSON 对象：" + ex.Message,
                        new JObject { ["field"] = names[0] });
                }
            }
            throw WorkerException.Validation(
                "参数 " + names[0] + " 必须是 JSON 对象或 JSON 字符串。",
                new JObject { ["field"] = names[0] });
        }

        public JObject RequireObject(string field, params string[] names)
        {
            var o = GetObject(names);
            if (o == null)
                throw WorkerException.Validation(field + " 不能为空。",
                    new JObject { ["field"] = field });
            return o;
        }
    }

    /// <summary>结果信封小工具：warnings 数组统一挂在 result.warnings。</summary>
    public static class ResultUtil
    {
        public static JObject NewResult(JArray warnings)
        {
            return new JObject { ["warnings"] = warnings ?? new JArray() };
        }

        public static void Warn(JArray warnings, string message)
        {
            if (warnings != null) warnings.Add(message);
        }

        public static JArray Strings(System.Collections.Generic.IEnumerable<string> values)
        {
            var arr = new JArray();
            foreach (var v in values) arr.Add(v);
            return arr;
        }
    }
}
