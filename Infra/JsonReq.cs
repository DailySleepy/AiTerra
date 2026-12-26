using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace AiTerra
{
	// 按语义槽位解析 HTTP JSON 参数：
	// - 键名统一忽略大小写与下划线（findOnly == find_only）
	// - 不做全局盲目改名，由各路由按参数槽位显式声明别名
	// - 支持严格未知字段拒收，并自动放行 MCP 前端透传控制键（noWait/here/full/ai/port）
	internal sealed class JsonReq
	{
		static readonly HashSet<string> PassthroughKeys = new(StringComparer.Ordinal)
		{
			"nowait", "here", "full", "ai", "port",
		};

		readonly Dictionary<string, (string RawKey, JsonElement Val)> _map = new(StringComparer.Ordinal);
		readonly List<string> _rawKeys = new();

		public bool Empty => _map.Count == 0;
		public IReadOnlyList<string> RawKeys => _rawKeys;

		public static string NormKey(string key)
		{
			if (string.IsNullOrEmpty(key)) return "";
			var sb = new StringBuilder(key.Length);
			foreach (char c in key)
			{
				if (c == '_' || c == '-') continue;
				sb.Append(char.ToLowerInvariant(c));
			}
			return sb.ToString();
		}

		public static bool TryParse(string payload, out JsonReq req, out JsonException err)
		{
			req = new JsonReq();
			err = null;
			if (string.IsNullOrWhiteSpace(payload)) return true;
			try
			{
				using var doc = JsonDocument.Parse(payload);
				if (doc.RootElement.ValueKind != JsonValueKind.Object)
				{
					err = new JsonException("请求体必须是 JSON 对象");
					return false;
				}
				foreach (var prop in doc.RootElement.EnumerateObject())
				{
					string nk = NormKey(prop.Name);
					req._rawKeys.Add(prop.Name);
					req._map[nk] = (prop.Name, prop.Value.Clone());
				}
				return true;
			}
			catch (JsonException e)
			{
				err = e;
				return false;
			}
		}

		public bool Has(params string[] aliases)
		{
			foreach (var a in aliases)
				if (_map.ContainsKey(NormKey(a))) return true;
			return false;
		}

		public bool TryGet(out JsonElement val, out string matchedRawKey, params string[] aliases)
		{
			foreach (var a in aliases)
			{
				if (_map.TryGetValue(NormKey(a), out var hit))
				{
					val = hit.Val;
					matchedRawKey = hit.RawKey;
					return true;
				}
			}
			val = default;
			matchedRawKey = null;
			return false;
		}

		public bool TryGet(out JsonElement val, params string[] aliases) => TryGet(out val, out _, aliases);

		public string Str(params string[] aliases)
		{
			if (!TryGet(out var el, aliases)) return null;
			return el.ValueKind switch
			{
				JsonValueKind.String => (el.GetString() ?? "").Trim(),
				JsonValueKind.Number => TryLong(el, out long n) ? n.ToString(CultureInfo.InvariantCulture) : el.GetRawText(),
				JsonValueKind.True => "true",
				JsonValueKind.False => "false",
				JsonValueKind.Null => null,
				_ => null,
			};
		}

		public int? Int(params string[] aliases)
		{
			if (!TryGet(out var el, aliases)) return null;
			return TryLong(el, out long v) && v >= int.MinValue && v <= int.MaxValue ? (int)v : null;
		}

		public long? Long(params string[] aliases)
		{
			if (!TryGet(out var el, aliases)) return null;
			return TryLong(el, out long v) ? v : null;
		}

		public bool? Bool(params string[] aliases)
		{
			if (!TryGet(out var el, aliases)) return null;
			if (el.ValueKind == JsonValueKind.True) return true;
			if (el.ValueKind == JsonValueKind.False) return false;
			if (el.ValueKind == JsonValueKind.String)
			{
				string s = (el.GetString() ?? "").Trim().ToLowerInvariant();
				if (s is "true" or "1" or "on") return true;
				if (s is "false" or "0" or "off") return false;
			}
			return null;
		}

		public List<string> StrList(params string[] aliases)
		{
			var list = new List<string>();
			if (!TryGet(out var el, aliases)) return list;
			if (el.ValueKind == JsonValueKind.Array)
			{
				foreach (var item in el.EnumerateArray())
				{
					if (item.ValueKind == JsonValueKind.String)
					{
						string s = (item.GetString() ?? "").Trim();
						if (s.Length > 0) list.Add(s);
					}
					else if (item.ValueKind == JsonValueKind.Number)
					{
						list.Add(TryLong(item, out long n) ? n.ToString(CultureInfo.InvariantCulture) : item.GetRawText());
					}
				}
			}
			else if (el.ValueKind == JsonValueKind.String)
			{
				foreach (var part in (el.GetString() ?? "").Split(new[] { ',', '，', '、', ';', '；' }, StringSplitOptions.RemoveEmptyEntries))
				{
					string s = part.Trim();
					if (s.Length > 0) list.Add(s);
				}
			}
			else if (el.ValueKind == JsonValueKind.Number)
			{
				list.Add(TryLong(el, out long n) ? n.ToString(CultureInfo.InvariantCulture) : el.GetRawText());
			}
			return list;
		}

		public List<int> IntList(params string[] aliases)
		{
			var list = new List<int>();
			if (!TryGet(out var el, aliases)) return list;
			if (el.ValueKind == JsonValueKind.Array)
			{
				foreach (var item in el.EnumerateArray())
					if (TryLong(item, out long v) && v >= int.MinValue && v <= int.MaxValue) list.Add((int)v);
			}
			else if (TryLong(el, out long single) && single >= int.MinValue && single <= int.MaxValue)
			{
				list.Add((int)single);
			}
			else if (el.ValueKind == JsonValueKind.String)
			{
				foreach (var part in (el.GetString() ?? "").Split(new[] { ',', '，', ' ' }, StringSplitOptions.RemoveEmptyEntries))
					if (TryLongText(part, out long v) && v >= int.MinValue && v <= int.MaxValue) list.Add((int)v);
			}
			return list;
		}

		public bool TryPoint(out int x, out int y, string[] xAliases = null, string[] yAliases = null)
		{
			int? px = Int(xAliases ?? new[] { "gx", "x" });
			int? py = Int(yAliases ?? new[] { "gy", "y" });
			if (px.HasValue && py.HasValue) { x = px.Value; y = py.Value; return true; }
			x = y = 0;
			return false;
		}

		public List<string> UnknownKeys(params string[] allowedKeys)
		{
			var allow = new HashSet<string>(PassthroughKeys, StringComparer.Ordinal);
			foreach (var k in allowedKeys) allow.Add(NormKey(k));
			var bad = new List<string>();
			foreach (var raw in _rawKeys)
			{
				if (!allow.Contains(NormKey(raw))) bad.Add(raw);
			}
			return bad;
		}

		public static (int Status, string Body) UnknownKeysFail(string op, List<string> unknown, string usage)
		{
			string keysJson = "[" + string.Join(",", unknown.Select(k => "\"" + Esc(k) + "\"")) + "]";
			string msg = $"存在未识别参数 {string.Join(", ", unknown)}，已拒绝执行以防误操作。正确用法：{usage}";
			return (400, "{\"ok\":false,\"accepted\":false,\"error\":\"unknown_params\",\"unknown_keys\":" + keysJson
				+ ",\"detail\":\"" + Esc(msg) + "\",\"usage\":\"" + Esc(usage)
				+ "\",\"help\":\"GET /help?op=" + Esc(op.TrimStart('/')) + "\"}");
		}

		public static bool TryLong(JsonElement e, out long v)
		{
			v = 0;
			switch (e.ValueKind)
			{
				case JsonValueKind.Number:
					if (e.TryGetInt64(out v)) return true;
					return e.TryGetDouble(out double d) && Integral(d, out v);
				case JsonValueKind.String:
					return TryLongText(e.GetString(), out v);
				default:
					return false;
			}
		}

		public static bool TryLongText(string s, out long v)
		{
			v = 0;
			s = (s ?? "").Trim();
			if (s.Length == 0) return false;
			if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out v)) return true;
			return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) && Integral(d, out v);
		}

		static bool Integral(double d, out long v)
		{
			v = 0;
			if (double.IsNaN(d) || double.IsInfinity(d) || Math.Abs(d) > 9e15) return false;
			double r = Math.Round(d);
			if (Math.Abs(d - r) > 1e-6) return false;
			v = (long)r;
			return true;
		}

		static string Esc(string s)
		{
			if (string.IsNullOrEmpty(s)) return "";
			var sb = new StringBuilder(s.Length + 8);
			foreach (char c in s)
			{
				switch (c)
				{
					case '\\': sb.Append("\\\\"); break;
					case '"': sb.Append("\\\""); break;
					case '\n': sb.Append("\\n"); break;
					case '\r': sb.Append("\\r"); break;
					case '\t': sb.Append("\\t"); break;
					default: sb.Append(c); break;
				}
			}
			return sb.ToString();
		}
	}
}
