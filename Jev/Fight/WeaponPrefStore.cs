using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

namespace AiTerra
{
	// 【角色级武器偏好与职业过滤核心】(纯 C#，零 tML 依赖，供 WeaponPriority 和离线单测共用)
	// 管理每个角色独立的 prefer(真人推荐置顶) / ban(真人拉黑禁用)，避免污染同职业其他队友的公共排序表；
	// 并封装「邪恶 Boss(世吞/克脑)后严格同职业限制」与「真人偏好 > 优先表」的纯决策规则。
	public sealed class WeaponPrefStore
	{
		public sealed class PlayerPref
		{
			public List<string> PreferRaw { get; } = new();
			public List<int> PreferIds { get; } = new();
			public List<string> BanRaw { get; } = new();
			public List<int> BanIds { get; } = new();
		}

		readonly Dictionary<string, PlayerPref> _prefs = new(StringComparer.OrdinalIgnoreCase);

		public void Clear() => _prefs.Clear();

		public void LoadFrom(JsonNode playerPrefsNode, Func<string, int> resolver)
		{
			_prefs.Clear();
			if (playerPrefsNode is not JsonObject obj) return;
			foreach (var kv in obj)
			{
				if (kv.Value is not JsonObject po) continue;
				var pref = new PlayerPref();
				if (po["prefer"] is JsonArray pa)
				{
					foreach (var n in pa)
					{
						string s = n is JsonValue v && v.TryGetValue(out string txt) ? txt : n?.ToJsonString() ?? "";
						if (string.IsNullOrWhiteSpace(s)) continue;
						int id = resolver(s);
						if (id > 0 && !pref.PreferIds.Contains(id))
						{
							pref.PreferRaw.Add(s);
							pref.PreferIds.Add(id);
						}
					}
				}
				if (po["ban"] is JsonArray ba)
				{
					foreach (var n in ba)
					{
						string s = n is JsonValue v && v.TryGetValue(out string txt) ? txt : n?.ToJsonString() ?? "";
						if (string.IsNullOrWhiteSpace(s)) continue;
						int id = resolver(s);
						if (id > 0 && !pref.BanIds.Contains(id))
						{
							pref.BanIds.Add(id);
							pref.BanRaw.Add(s);
						}
					}
				}
				// 同时出现在 prefer 和 ban 时以 ban 清理 prefer（不冲突）
				foreach (int bid in pref.BanIds)
				{
					int idx = pref.PreferIds.IndexOf(bid);
					if (idx >= 0) { pref.PreferIds.RemoveAt(idx); pref.PreferRaw.RemoveAt(idx); }
				}
				if (pref.PreferIds.Count > 0 || pref.BanIds.Count > 0)
					_prefs[kv.Key] = pref;
			}
		}

		public JsonObject ToJsonObject()
		{
			var root = new JsonObject();
			foreach (var kv in _prefs.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
			{
				if (kv.Value.PreferRaw.Count == 0 && kv.Value.BanRaw.Count == 0) continue;
				var po = new JsonObject();
				var pa = new JsonArray();
				foreach (var s in kv.Value.PreferRaw) pa.Add(s);
				var ba = new JsonArray();
				foreach (var s in kv.Value.BanRaw) ba.Add(s);
				po["prefer"] = pa;
				po["ban"] = ba;
				root[kv.Key] = po;
			}
			return root;
		}

		public bool HasAny => _prefs.Any(kv => kv.Value.PreferIds.Count > 0 || kv.Value.BanIds.Count > 0);

		PlayerPref GetOrCreate(string playerName)
		{
			if (!_prefs.TryGetValue(playerName, out var p))
				_prefs[playerName] = p = new PlayerPref();
			return p;
		}

		void PruneIfEmpty(string playerName)
		{
			if (_prefs.TryGetValue(playerName, out var p) && p.PreferIds.Count == 0 && p.BanIds.Count == 0)
				_prefs.Remove(playerName);
		}

		public void Prefer(string playerName, int type, string entryText)
		{
			if (string.IsNullOrWhiteSpace(playerName) || type <= 0) return;
			var p = GetOrCreate(playerName);
			// 若原本在 ban 中，自动移出 ban
			RemoveBanFrom(p, type);
			int idx = p.PreferIds.IndexOf(type);
			if (idx >= 0) { p.PreferIds.RemoveAt(idx); p.PreferRaw.RemoveAt(idx); }
			p.PreferIds.Insert(0, type);
			p.PreferRaw.Insert(0, entryText);
		}

		public bool Unprefer(string playerName, int type)
		{
			if (string.IsNullOrWhiteSpace(playerName) || !_prefs.TryGetValue(playerName, out var p)) return false;
			int idx = p.PreferIds.IndexOf(type);
			if (idx < 0) return false;
			p.PreferIds.RemoveAt(idx);
			p.PreferRaw.RemoveAt(idx);
			PruneIfEmpty(playerName);
			return true;
		}

		public void Ban(string playerName, int type, string entryText)
		{
			if (string.IsNullOrWhiteSpace(playerName) || type <= 0) return;
			var p = GetOrCreate(playerName);
			int pidx = p.PreferIds.IndexOf(type);
			if (pidx >= 0) { p.PreferIds.RemoveAt(pidx); p.PreferRaw.RemoveAt(pidx); }
			if (!p.BanIds.Contains(type))
			{
				p.BanIds.Add(type);
				p.BanRaw.Add(entryText);
			}
		}

		public bool Unban(string playerName, int type)
		{
			if (string.IsNullOrWhiteSpace(playerName) || !_prefs.TryGetValue(playerName, out var p)) return false;
			bool removed = RemoveBanFrom(p, type);
			PruneIfEmpty(playerName);
			return removed;
		}

		static bool RemoveBanFrom(PlayerPref p, int type)
		{
			int idx = p.BanIds.IndexOf(type);
			if (idx < 0) return false;
			p.BanIds.RemoveAt(idx);
			if (idx < p.BanRaw.Count) p.BanRaw.RemoveAt(idx);
			return true;
		}

		public void ClearPlayer(string playerName)
		{
			if (!string.IsNullOrWhiteSpace(playerName)) _prefs.Remove(playerName);
		}

		public bool IsBanned(string playerName, int type) =>
			!string.IsNullOrWhiteSpace(playerName) && type > 0
			&& _prefs.TryGetValue(playerName, out var p) && p.BanIds.Contains(type);

		public int PreferIndex(string playerName, int type)
		{
			if (string.IsNullOrWhiteSpace(playerName) || type <= 0 || !_prefs.TryGetValue(playerName, out var p))
				return int.MaxValue;
			int idx = p.PreferIds.IndexOf(type);
			return idx >= 0 ? idx : int.MaxValue;
		}

		public List<int> PreferIdsOf(string playerName) =>
			!string.IsNullOrWhiteSpace(playerName) && _prefs.TryGetValue(playerName, out var p)
				? new List<int>(p.PreferIds)
				: new List<int>();

		public List<int> BanIdsOf(string playerName) =>
			!string.IsNullOrWhiteSpace(playerName) && _prefs.TryGetValue(playerName, out var p)
				? new List<int>(p.BanIds)
				: new List<int>();

		// 方案 A：真人 prefer 仅保护同阶段武器，防止旧武器在跨阶段换代后卡死新毕业武器。
		// 当候选武器满足以下任一条件时，允许直接超越旧 prefer（并放开自动降权保护）：
		//   1. 两者均有静态职业排名，且候选领先至少 PreferOverrideRankGap（15）名（跨阶段换代）；
		//   2. 候选有效 DPS 达到旧 prefer 的 PreferOverrideDpsRatio（1.8）倍及以上（跨代碾压）。
		public const int PreferOverrideRankGap = 15;
		public const float PreferOverrideDpsRatio = 1.8f;

		public static bool OutranksPreferred(int prefRank, float prefRate, int candRank, float candRate)
		{
			if (prefRank != int.MaxValue && candRank != int.MaxValue && prefRank - candRank >= PreferOverrideRankGap)
				return true;
			if (prefRate > 0f && candRate >= prefRate * PreferOverrideDpsRatio)
				return true;
			return false;
		}

		// 纯决策规则：这把武器在当前规则下是否允许被自动战斗选用 / 换上热键栏
		//   1. 被当前角色 ban → 永远拒绝；
		//   2. 通用功能工具(召唤杖/哨兵杖/debuff武器/盾牌格挡) → 永远放行；
		//   3. 未进入严格同职业阶段(没绑职业 或 邪恶 Boss 未击败) → 放行；
		//   4. 已进入严格同职业阶段 → 仅放行本职业武器或真人显式 prefer 的武器；
		//      除非身上没有任何可用本职业武器(hasUsableClassWeapon == false)才保命兜底。
		public static bool AllowWeapon(
			bool isBanned,
			bool isUniversalUtility,
			bool strictClassActive,
			bool isOnClass,
			bool isExplicitlyPreferred,
			bool hasUsableClassWeapon)
		{
			if (isBanned) return false;
			if (isUniversalUtility) return true;
			if (!strictClassActive) return true;
			if (isOnClass || isExplicitlyPreferred) return true;
			return !hasUsableClassWeapon;
		}
	}
}
