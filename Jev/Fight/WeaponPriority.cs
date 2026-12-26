using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【武器优先表】(11-19 主播:"把泰拉瑞亚所有类型的武器都分成 4 份 近战 魔法 远程 召唤,然后让我从高到低的来选那个武器先用,
	// 如果有了更好的就替换")。
	//   排序表:weapon_priority.json,每类一个从高到低的列表,主播自己改顺序。第一次用时从模组里的 Data/weapon_priority.json 复制出来,
	//           之后只读磁盘上那份(进世界读一次;改完文件后调一次 /weapon_priority 或 /weapon_class 就重读)。联机目录(tModLoader-MP\ClientA/ClientB/Server)共用上一层的一份。
	//   职业:同一份文件里 "players": {"角色名": "ranged"},每个角色一个职业;/weapon_class 改。没登记的角色不按排序(照旧)。
	//   选武器:WeaponRotation 照旧算"这一下打不打得到、每帧多少"。打得到(每帧 > 0)的几把里,
	//           本职业排序表里最靠前的先用;排序表里都没有的(别的职业的、模组武器)只在本职业的一把都打不到时按每帧伤害挑。
	//           所以射程、弹道、穿墙档、狙击规则、/weapon_only、穿插(枪在冷却时挥刀)都不变 —— 冷却中的枪这一下"打不到",自然轮到下一把。
	//   换快捷栏:背包里排序前 hotbar_keep 名(默认 3)的本职业武器不在快捷栏,就换上来:先顶掉快捷栏里排序更靠后的本职业武器,
	//             再用空格;打架时还可以挤杂物格。别的职业的武器、工具、召唤杖都不动。
	//           只在拿到本职业表里的武器时查(见下面"省资源")。
	//   召唤杖:召唤表的顺序也给 SummonUse 用(没召唤物时先召哪根),所有角色都用,不看职业
	public static class WeaponPriority
	{
		// 悠悠球单开一张(11-19 主播),也能当职业设:近战表里不含悠悠球
		public static readonly string[] Classes = { "melee", "yoyo", "ranged", "magic", "summon" };
		public static readonly Dictionary<string, string> ClassZh = new() { ["melee"] = "近战", ["yoyo"] = "悠悠球", ["ranged"] = "远程", ["magic"] = "魔法", ["summon"] = "召唤" };

		// 总开关(/weapon_priority {"on":false}),不存档
		public static bool Enabled = true;
		public static int HotbarKeep = 3;
		public static string LastSwap = "", LoadError = "";
		public static int Scans;   // 扫过几次背包(给 /weapon_class 看,验证没在乱扫)

		static readonly Dictionary<string, List<string>> _raw = new();
		static readonly Dictionary<string, List<int>> _types = new();
		static readonly Dictionary<string, Dictionary<int, int>> _rank = new();
		static readonly Dictionary<string, string> _players = new(StringComparer.OrdinalIgnoreCase);
		static readonly WeaponPrefStore _prefs = new();
		// 测试用覆写(null=读原版 NPC.downedBoss2)
		public static bool? StrictOverride;
		static JsonNode _notes;
		static DateTime _mtime;
		static uint _nextSwap;
		static bool _loaded;
		static string _path = "";

		// 【省资源】(11-19 主播:"武器排序是给自动战斗作为参考,但是不要调用太多占用资源";"获得武器时才检查,获得其他物品不检查")。
		//   排序表:进世界时读一次,缓存成 itemID → 名次的字典(_my 本人职业、_summon 召唤表)。之后不轮询文件,
		//           只在 /weapon_priority、/weapon_class 被调用时看一眼文件改没改(一次 stat)。
		//   选武器:只在 WeaponRotation 现有的候选循环里多查两次字典,不加遍历。
		//   换快捷栏:不定时扫背包。只在拿到一件本职业表里的武器那一刻(捡起/开袋/合成/购买,WeaponPriorityItem)记一笔 _pending,
		//             下一次空闲或打架时扫一遍背包、换完清掉;方块、材料、药水和表里没有的东西不触发
		static Dictionary<int, int> _my, _summon;
		static string _myName = "", _myClass = "";
		static bool _pending, _pendingCombatOnly, _ownsRanked;

		public static string FilePath { get { EnsureLoaded(); return _path; } }

		// ───── 职业和排名 ─────

		public static string ClassOf(Player p)
		{
			EnsureLoaded();
			return p != null && _players.TryGetValue(p.name ?? "", out var c) ? c : "";
		}

		// 本机角色的职业表绑定到 _my。读表、改职业、换角色进世界时调
		public static void Bind()
		{
			var p = Main.LocalPlayer;
			_myName = p?.name ?? "";
			_myClass = p != null && _players.TryGetValue(_myName, out var c) ? c : "";
			_my = _myClass.Length > 0 && _rank.TryGetValue(_myClass, out var r) && r.Count > 0 ? r : null;
			_summon = _rank.TryGetValue("summon", out var s) && s.Count > 0 ? s : null;
			_ownsRanked = false;
			_virt.Clear();
			_pending = _my != null;   // 换了表/职业:扫一次
			_pendingCombatOnly = false;
		}

		// 进世界后第一次被用到时读表、绑定(11-19 测试:进世界第 0 帧自动战斗就召唤物,比 PostUpdateEverything 早,当时表还没读,召错了杖)
		public static bool NeedBind;
		static void Ready() { if (NeedBind && !Main.gameMenu && Main.LocalPlayer?.active == true) { NeedBind = false; EnsureLoaded(force: true); Bind(); } }

		public static bool Active(Player p) => Enabled && _my != null && p != null && p.whoAmI == Main.myPlayer;

		public static int RankIn(string cls, int type)
		{
			EnsureLoaded();
			return _rank.TryGetValue(cls ?? "", out var d) && d.TryGetValue(type, out int r) ? r : int.MaxValue;
		}

		// 【表里没有的本职业武器按"伤害×出手频率"排进去】(11-23 大师第一天 克 bug 16 / 鱼 bug 1:联机那份表是旧的,
		// 太阳花法杖这些 Port145 新武器不在魔法表里,和别的职业的木弓一样都算"没排名",按每帧伤害比,木弓常常赢;
		// 主播批新表前克只能手动 /weapon_priority move)。
		// 现在:本职业(按物品的伤害类型认,悠悠球单算)但表里没有的武器,从表的最后一名往上找第一把"伤害×出手频率"比它高的,
		// 排在它后面一名(和原来那一名并列 → 并列的按这一下每帧伤害比)。都没它高就排第一。别的职业的照旧没排名,只在本职业的一把都打不到时用。
		// 召唤杖/哨兵杖只和表里的召唤杖/哨兵杖比,武器只和武器比。结果缓存,改表/换职业时清
		static readonly Dictionary<(string, int), int> _virt = new();

		static bool ClassMatch(string cls, Item it)
		{
			if (it == null || it.IsAir || it.damage <= 0) return false;
			bool yoyo = ItemID.Sets.Yoyo[it.type];
			string c = ClassOfItem(it);
			return cls == "yoyo" ? yoyo : cls == "melee" ? c == "melee" && !yoyo : c == cls;
		}

		// 面板伤害 × 每 60 帧出手几下(一下的动画 + reuseDelay;射击武器一下动画里按 useTime 出几发)
		static float RawScore(Item it)
		{
			int frames = Math.Max(1, it.useAnimation + Math.Max(0, it.reuseDelay));
			int shots = it.noMelee && it.useTime > 0 && it.useTime < it.useAnimation && !it.channel ? Math.Max(1, it.useAnimation / it.useTime) : 1;
			return it.damage * shots * 60f / frames;
		}

		static bool TryRank(string cls, Dictionary<int, int> table, int type, out int r)
		{
			if (table == null) { r = int.MaxValue; return false; }
			if (table.TryGetValue(type, out r)) return true;
			if (_virt.TryGetValue((cls, type), out r)) return r != int.MaxValue;
			r = int.MaxValue;
			if (ContentSamples.ItemsByType.TryGetValue(type, out var it) && IsCatalogWeaponOrTool(it) && ClassMatch(cls, it) && _types.TryGetValue(cls, out var list))
			{
				bool tool = SummonUse.IsSummonTool(it);
				float mine = RawScore(it);
				r = 0;
				// 从最后一名往上:第一把比它强的同类(同是召唤工具/同是武器)后面一名
				for (int k = list.Count - 1; k >= 0; k--)
				{
					int t = list[k];
					if (t <= 0 || !table.TryGetValue(t, out int tr) || !ContentSamples.ItemsByType.TryGetValue(t, out var o) || SummonUse.IsSummonTool(o) != tool) continue;
					if (RawScore(o) > mine) { r = tr + 1; break; }
				}
				DiagLog.Write($"[weapon_priority] {Lang.GetItemNameValue(type)} 不在{ClassZh.GetValueOrDefault(cls, cls)}表里,按伤害×出手频率 {mine:0} 排第 {r + 1}");
			}
			_virt[(cls, type)] = r;
			return r != int.MaxValue;
		}

		static bool IsCatalogWeaponOrTool(Item it) => it.damage > 0 && it.useStyle != 0 && it.ammo <= 0 && !it.consumable && it.pick <= 0 && it.axe <= 0 && it.hammer <= 0 && it.fishingPole <= 0 && !it.accessory && it.createTile < 0;

		static bool MyRank(int type, out int r) => TryRank(_myClass, _my, type, out r);
		static int RankOr(int type) => MyRank(type, out int r) ? r : int.MaxValue;

		// 这件是不是本人职业的(表里有,或者按上面排得进去)。给 WeaponRotation.MaxReachPx 用
		public static bool OnClass(Player p, Item it)
		{
			Ready();
			return Active(p) && it != null && !it.IsAir && MyRank(it.type, out _);
		}

		public static string MyClass => _myClass;

		// 【本机角色职业表里的名次】(12-05 InvTidy 判"淘汰武器"用):表里写了的按表,表里没写的本职业武器按"伤害×出手频率"排进去(TryRank)。
		// 不看总开关 Enabled(关了排序也照样能判谁更强);不是本机角色/没设职业返回 false
		public static bool RankOf(Player p, Item it, out int r)
		{
			Ready();
			r = int.MaxValue;
			if (p == null || it == null || it.IsAir || p.whoAmI != Main.myPlayer || _my == null) return false;
			return MyRank(it.type, out r);
		}

		// 【角色独立偏好与邪恶 Boss 后严格职业限制】
		public static bool StrictClassActive(Player p)
		{
			Ready();
			bool downed = StrictOverride ?? NPC.downedBoss2;
			return downed && Active(p);
		}

		public static bool IsUniversalUtility(Item it) =>
			it != null && !it.IsAir && (SummonUse.IsSummonTool(it) || DebuffWeapon.Applies(it) || ShieldParry.IsShieldItem(it.type));

		public static bool IsBanned(Player p, int type)
		{
			Ready();
			return p != null && _prefs.IsBanned(p.name, type);
		}

		public static int PreferIndex(Player p, int type)
		{
			Ready();
			return p != null ? _prefs.PreferIndex(p.name, type) : int.MaxValue;
		}

		public static List<int> PreferIdsOf(string playerName) { EnsureLoaded(); return _prefs.PreferIdsOf(playerName); }
		public static List<int> BanIdsOf(string playerName) { EnsureLoaded(); return _prefs.BanIdsOf(playerName); }

		// 身上(快捷栏+背包前 50 格)有没有至少一把当前可用的本职业主武器(或真人显式 prefer 且可用的)
		public static bool HasUsableClassWeapon(Player p)
		{
			Ready();
			if (!Active(p)) return false;
			int end = Math.Min(50, p.inventory.Length);
			for (int i = 0; i < end; i++)
			{
				var it = p.inventory[i];
				if (it == null || it.IsAir || it.consumable || IsUniversalUtility(it) || IsBanned(p, it.type)) continue;
				if (!MyRank(it.type, out _) && PreferIndex(p, it.type) == int.MaxValue) continue;
				if (Combat.Usable(p, i)) return true;
			}
			return false;
		}

		// 这把武器在当前职业与进度规则下是否允许被自动战斗使用 / 换上热键栏
		public static bool AllowWeapon(Player p, Item it)
		{
			Ready();
			if (p == null || it == null || it.IsAir) return false;
			bool banned = IsBanned(p, it.type);
			bool util = IsUniversalUtility(it);
			bool strict = StrictClassActive(p);
			bool onClass = strict && MyRank(it.type, out _);
			bool preferred = PreferIndex(p, it.type) < int.MaxValue;
			bool hasClass = strict && !onClass && !preferred && HasUsableClassWeapon(p);
			return WeaponPrefStore.AllowWeapon(banned, util, strict, onClass, preferred, hasClass);
		}

		// 【统一预估有效 DPS】(用职业/饰品加成后的真实面板 p.GetWeaponDamage × 出手频率，替代老代码傻比基础单发 it.damage)
		public static float EstimatedDps(Player p, Item it)
		{
			if (p == null || it == null || it.IsAir || it.damage <= 0) return 0f;
			float dmg = p.GetWeaponDamage(it);
			if (it.useAmmo > AmmoID.None && p.PickAmmo(it, out _, out _, out int ammoDmg, out _, out _, true))
				dmg = MathF.Max(dmg, ammoDmg);
			int anim = Math.Max(1, CombinedHooks.TotalAnimationTime(it.useAnimation, p, it));
			int frames = Math.Max(1, anim + 1 + Math.Max(0, it.reuseDelay));
			int useT = Math.Max(1, CombinedHooks.TotalUseTime(it.useTime, p, it));
			float shots = it.noMelee && useT < anim && !it.channel ? MathF.Max(1f, (float)anim / useT) : 1f;
			if (WeaponRotation.Channel(it))
				return dmg * 60f / useT;
			return dmg * shots * 60f / frames;
		}

		// 【WeaponRotation 的钩子】cand 这一下每帧 candRate,当前最好的是 cur(每帧 curRate)。
		// 返回 null = 不归排序管(没开、有一把打不到、两把排名一样),照旧比每帧伤害;true/false = 按排序定。只查两次缓存字典
		public static bool? Prefer(Player p, Item cand, float candRate, Item cur, float curRate)
		{
			Ready();
			if (p == null || cand == null || cur == null || candRate <= 0f || curRate <= 0f || p.whoAmI != Main.myPlayer) return null;
			// 最高优先级：真人针对当前角色的 prefer 列表（同阶保护；跨阶领先 ≥15 名或有效 DPS ≥1.8x 时允许新武器自动让位超越）
			int pc = PreferIndex(p, cand.type);
			int pu = PreferIndex(p, cur.type);
			if (pc != pu)
			{
				if (pc < int.MaxValue && pu < int.MaxValue) return pc < pu;
				int rCand = MyRank(cand.type, out int ca) ? ca : int.MaxValue;
				int rCur = MyRank(cur.type, out int cb) ? cb : int.MaxValue;
				if (pc < int.MaxValue)
					return !WeaponPrefStore.OutranksPreferred(rCand, candRate, rCur, curRate);
				return WeaponPrefStore.OutranksPreferred(rCur, curRate, rCand, candRate);
			}

			var my = _my;
			if (my == null || !Enabled) return null;
			int rc = MyRank(cand.type, out int a) ? a : int.MaxValue;
			int ru = MyRank(cur.type, out int b) ? b : int.MaxValue;
			if (rc == ru) return null;
			return rc < ru;
		}

		// 判断某把 prefer 武器是否已被身上现有的更高阶本职业武器甩开 ≥ PreferOverrideRankGap 名（用于热键栏换代不卡死）
		static int BestOwnedClassRank(Player p)
		{
			if (!Active(p)) return int.MaxValue;
			int best = int.MaxValue;
			int end = Math.Min(50, p.inventory.Length);
			for (int i = 0; i < end; i++)
			{
				var o = p.inventory[i];
				if (o == null || o.IsAir || o.consumable || o.damage <= 0 || DebuffWeapon.Applies(o) || IsBanned(p, o.type)) continue;
				if (MyRank(o.type, out int ro) && ro < best) best = ro;
			}
			return best;
		}

		static bool IsPreferOutdatedByRank(Player p, int type, int bestOwnedRank)
		{
			if (bestOwnedRank == int.MaxValue) return false;
			return MyRank(type, out int r) && r - bestOwnedRank >= WeaponPrefStore.PreferOverrideRankGap;
		}

		public static bool IsPreferOutranked(Player p, Item prefItem, float prefRate, Item candItem, float candRate)
		{
			Ready();
			if (p == null || prefItem == null || candItem == null) return false;
			int rPref = MyRank(prefItem.type, out int pa) ? pa : int.MaxValue;
			int rCand = MyRank(candItem.type, out int ca) ? ca : int.MaxValue;
			return WeaponPrefStore.OutranksPreferred(rPref, prefRate, rCand, candRate);
		}

		// 【SummonUse 的钩子】召唤杖/哨兵杖按召唤表的顺序挑,表里没有的按原来的分(伤害×出手频率)排在后面
		public static float StaffScore(Item it, float fallback)
		{
			Ready();
			var s = _summon;
			if (s == null || !Enabled || it == null || it.IsAir || !TryRank("summon", s, it.type, out int r)) return fallback;
			return 1_000_000f - r;
		}

		// 【拿到一件东西】WeaponPriorityItem 的 OnPickup/OnCreated 调。只有本职业表里的武器才记一笔
		// fresh:自己做的/买的(OnCreated 的配方、购买)—— 12-07 修 12-06 克 K3:魔法竖琴做出来在表里排第 86,不在前 hotbar_keep 名,
		// 一直躺在背包 27 格;吹叶机(第 9)开袋就自动进了快捷栏,看着不一致,主播提醒才手动挪。现在自己做/买的武器另记一笔(_fresh),
		// 下一次换快捷栏时:快捷栏有空格就放进去;没空格就顶掉快捷栏里排得比它靠后的本职业武器(前 N 名和专门用途的不动);都不行就记一句原因
		public static void Gained(Item it, Player p, bool fresh = false)
		{
			Ready();
			if (it == null || it.IsAir || p == null || p.whoAmI != Main.myPlayer || IsBanned(p, it.type)) return;
			if (StrictClassActive(p) && !IsUniversalUtility(it) && !MyRank(it.type, out _) && PreferIndex(p, it.type) == int.MaxValue) return;
			if (fresh && Enabled && IsCatalogWeaponOrTool(it) && _my != null)
			{
				_fresh.Add(it.type);
				_pending = true;
				_pendingCombatOnly = false;
			}
			var my = _my;
			if (my == null || !Enabled || it.damage <= 0 || (!MyRank(it.type, out _) && PreferIndex(p, it.type) == int.MaxValue)) return;
			_pending = true;
			_pendingCombatOnly = false;
		}

		public static bool Pending => _pending && !_pendingCombatOnly && Enabled;

		public static void MarkPending() { _pending = _my != null; _pendingCombatOnly = false; }

		// 【身上本职业排前 HotbarKeep 名的武器】(11-27 大师第五天 克:Nek 让克先用毒气瓶,法表挪到第 1,可新捡的致命球法杖召唤时
		// PlaceAction.FreeHotbarSlot 按"热键栏里有同类伤害更高的"把毒气瓶当弱的挤回背包,KeepInHotbar 只在捡到本职业武器时才查,
		// 一直没换回来,自动战斗一直用彩虹魔杖)。和 KeepInHotbar 要换上快捷栏的是同一批(不算消耗品、黄金雨这类场地/挂 debuff 的),
		// 不看这一下有没有蓝/弹药:蓝空了也别被挤走。PlaceAction.Special 拿它当"专门用途",别的活换栏时不顶掉
		public static bool TopOwned(Player p, Item it)
		{
			Ready();
			if (p == null || it == null || it.IsAir || it.consumable || it.damage <= 0 || IsBanned(p, it.type)) return false;
			int keep = Math.Max(1, HotbarKeep);
			int bestOwnedRank = BestOwnedClassRank(p);
			if (PreferIndex(p, it.type) < keep && !IsPreferOutdatedByRank(p, it.type, bestOwnedRank)) return true;
			if (!Active(p) || !MyRank(it.type, out int r)) return false;
			var better = new HashSet<int>();
			for (int i = 0; i < 50 && i < p.inventory.Length; i++)
			{
				var o = p.inventory[i];
				if (o == null || o.IsAir || o.type == it.type || o.consumable || o.damage <= 0 || DebuffWeapon.Applies(o) || IsBanned(p, o.type)) continue;
				if (MyRank(o.type, out int ro) && ro < r && better.Add(o.type) && better.Count >= keep) return false;
			}
			return true;
		}

		// ───── 换快捷栏 ─────

		// Combat.KeepBestInHotbar 开头调(combat=true),拿到武器后 WeaponPrioritySystem 空闲时调(combat=false,不挤杂物格)。
		// 没有待查的就直接返回上次的结论,不扫背包。
		// 返回 true = 归排序管了(老的"按伤害换最强"别再换,不然两边来回换)
		public static bool KeepInHotbar(Player p, bool combat)
		{
			Ready();
			if (!Active(p)) return false;
			if (!_pending || (_pendingCombatOnly && !combat) || Main.GameUpdateCount < _nextSwap) return _ownsRanked;
			// 12-07 K3:自己刚做/刚买的武器先放快捷栏(见 Gained 的 fresh)
			if (_fresh.Count > 0)
			{
				int moved = PlaceFresh(p);
				if (moved == 1) { _nextSwap = Main.GameUpdateCount + 30; _pending = true; return true; }
				if (moved == 2) { _pending = true; return _ownsRanked; }   // 挥到一半,过会儿再来
			}
			var rank = _my;
			int bestOwnedRank = BestOwnedClassRank(p);
			var owned = new List<(int slot, int type, int r)>();
			for (int i = 0; i < 50; i++)
			{
				var it = p.inventory[i];
				if (it == null || it.IsAir || it.consumable || IsBanned(p, it.type)) continue;
				if (DebuffWeapon.Applies(it) || !Combat.Usable(p, i)) continue;
				int prefIdx = PreferIndex(p, it.type);
				if (prefIdx < int.MaxValue && !IsPreferOutdatedByRank(p, it.type, bestOwnedRank))
				{
					// 真人显式 prefer 的同阶武器排在最前（负名次，按 prefer 顺序）；已被跨代武器甩开 ≥15 名时自动回退正常名次
					owned.Add((i, it.type, -10000 + prefIdx));
					continue;
				}
				if (!MyRank(it.type, out int r)) continue;
				owned.Add((i, it.type, r));
			}
			_ownsRanked = owned.Count > 0;
			_pending = false;
			Scans++;
			if (owned.Count == 0) return false;
			var targets = owned.OrderBy(o => o.r).Select(o => o.type).Distinct().Take(Math.Max(1, HotbarKeep)).ToList();
			foreach (int t in targets)
			{
				bool inBar = false;
				for (int i = 0; i < 10; i++) if (p.inventory[i]?.type == t) { inBar = true; break; }
				if (inBar) continue;
				int src = owned.First(o => o.type == t && o.slot >= 10).slot;
				int incomingR = owned.First(o => o.type == t).r;
				int dst = HotbarSlotFor(p, rank, targets, incomingR, combat && t == targets[0], out string why);
				if (dst < 0)
				{
					// 第 2、3 名放不下就算了(快捷栏满、它前面的都比它强);第 1 名放不下才记一笔,
					// 不是打架时就留给下次打架(那时可以挤杂物格),闲着不再重试
					if (t == targets[0])
					{
						Note($"想把 {Lang.GetItemNameValue(t)}(第{RankOr(t) + 1})换上快捷栏,{why}");
						if (!combat) { _pending = true; _pendingCombatOnly = true; }
					}
					continue;
				}
				if (dst == p.selectedItem && (p.itemAnimation > 0 || p.channel)) { _pending = true; return true; }   // 挥到一半不换,过会儿再来
				var old = p.inventory[dst];
				string oldName = old == null || old.IsAir ? "空格" : old.Name;
				InventorySwap.SwapSlots(src, dst);
				_nextSwap = Main.GameUpdateCount + 30;
				_pending = true;   // 一次只换一把,半秒后再看下一把
				Note($"排序第{RankOr(t) + 1}的 {Lang.GetItemNameValue(t)} 从背包 {src} 换到快捷栏 {dst}(换下 {oldName})");
				return true;
			}
			return true;
		}

		// ───── 12-07 K3:自己做/买的武器放快捷栏 ─────
		static readonly HashSet<int> _fresh = new();

		// 快捷栏里这一格能不能给别的武器让位:专门用途(召唤杖/哨兵杖/黄金雨/雨云/地狱烙印)、锁定的那把不让
		static bool Special(Item it) =>
			SummonUse.IsSummonTool(it) || DebuffWeapon.Applies(it) || ShieldParry.IsShieldItem(it.type)
			|| WeaponRotation.OnlyItem > 0 && it.type == WeaponRotation.OnlyItem;

		// 放一件 fresh 武器。返回 1 换了一把、2 挥到一半等会儿、0 这次没换(都处理完或放不下,放不下记原因)
		static int PlaceFresh(Player p)
		{
			foreach (int t in _fresh.ToList())
			{
				bool inBar = false;
				for (int i = 0; i < 10; i++) if (p.inventory[i]?.type == t) { inBar = true; break; }
				int src = -1;
				for (int i = 10; i < 50 && src < 0; i++) if (p.inventory[i] is { IsAir: false } x && x.type == t) src = i;
				if (inBar || src < 0) { _fresh.Remove(t); continue; }
				int myR = RankOr(t);
				int dst = -1;
				for (int i = 0; i < 10 && dst < 0; i++) if (p.inventory[i] == null || p.inventory[i].IsAir) dst = i;
				if (dst < 0 && myR != int.MaxValue)
				{
					// 顶掉快捷栏里排得比它靠后、又不在身上前 hotbar_keep 名里的本职业武器(排得最后的那把)
					int worstR = myR;
					for (int i = 0; i < 10; i++)
					{
						var it = p.inventory[i];
						if (it == null || it.IsAir || Special(it) || !MyRank(it.type, out int r) || TopOwned(p, it)) continue;
						if (r > worstR) { worstR = r; dst = i; }
					}
				}
				_fresh.Remove(t);
				if (dst < 0)
				{
					Note($"新做/买的 {Lang.GetItemNameValue(t)}(本职业表{(myR == int.MaxValue ? "里没有" : $"第{myR + 1}")})没放进快捷栏:快捷栏没空格,也没有排得比它靠后的本职业武器可顶;"
						+ "要用就 /weapon_priority {\"move\":\"名字\",\"to\":1,\"apply\":true} 或 /weapon_only 锁它(锁的会自动挪进快捷栏)");
					continue;
				}
				if (dst == p.selectedItem && (p.itemAnimation > 0 || p.channel)) { _fresh.Add(t); return 2; }
				var old = p.inventory[dst];
				string oldName = old == null || old.IsAir ? "空格" : old.Name;
				InventorySwap.SwapSlots(src, dst);
				Note($"新做/买的 {Lang.GetItemNameValue(t)} 从背包 {src} 放进快捷栏 {dst}(换下 {oldName})");
				return 1;
			}
			return 0;
		}

		// 【锁定的武器挪进快捷栏】(12-07 K3:克 /weapon_only 锁了魔法竖琴,可它在背包 27 格,自动战斗只用快捷栏,锁了等于没用)。
		// 已经在快捷栏 / 身上没有:不动。挪的格子:空格 → 本职业排得最后的普通武器 → 别的普通武器(不动专门用途的、工具);都没有返回 -1
		public static int ForceToHotbar(Player p, int type, out string note)
		{
			note = "";
			if (p == null || type <= 0) return -1;
			for (int i = 0; i < 10; i++) if (p.inventory[i]?.type == type) { note = $"已经在快捷栏 {i}"; return i; }
			int src = -1;
			for (int i = 10; i < 50 && src < 0; i++) if (p.inventory[i] is { IsAir: false } x && x.type == type) src = i;
			if (src < 0) { note = "背包里没有这件(锁了也用不上;在箱子/宠物里先取出来)"; return -1; }
			int dst = -1;
			for (int i = 0; i < 10 && dst < 0; i++) if (p.inventory[i] == null || p.inventory[i].IsAir) dst = i;
			if (dst < 0)
			{
				int worstR = -1;
				for (int i = 0; i < 10; i++)
				{
					var it = p.inventory[i];
					if (it == null || it.IsAir || it.type == type || Special(it) || !MyRank(it.type, out int r)) continue;
					if (r > worstR) { worstR = r; dst = i; }
				}
			}
			if (dst < 0)
				for (int i = 9; i >= 0 && dst < 0; i--)
				{
					var it = p.inventory[i];
					if (it != null && !it.IsAir && it.type != type && it.damage > 0 && !it.consumable && it.pick <= 0 && it.axe <= 0 && it.hammer <= 0 && it.fishingPole <= 0 && !Special(it)) dst = i;
				}
			if (dst < 0) { note = "快捷栏没空格,也没有能换下去的普通武器(只剩工具/专门用途的);手动腾一格再锁"; return -1; }
			if (dst == p.selectedItem && (p.itemAnimation > 0 || p.channel)) p.itemAnimation = 0;
			var old = p.inventory[dst];
			string oldName = old == null || old.IsAir ? "空格" : old.Name;
			InventorySwap.SwapSlots(src, dst);
			note = $"从背包 {src} 挪进快捷栏 {dst}(换下 {oldName})";
			Note($"锁定的 {Lang.GetItemNameValue(type)} " + note);
			return dst;
		}

		static void Note(string s)
		{
			if (s == LastSwap) return;
			LastSwap = s;
			DiagLog.Write("[weapon_priority] " + s);
		}

		// 快捷栏哪一格给它(它排第 incomingR):
		//   ① 本职业排序表里、不在前 N 名的那几把里排得最靠后的;② 空格;
		//   ③ 本职业里排得比它靠后的(前 N 名里的也算:快捷栏满了时"有了更好的就替换",被换下的回背包);
		//   ④ 只给第 1 名、只在打架时:挤杂物(不是武器、工具、召唤杖、鱼竿)
		static int HotbarSlotFor(Player p, Dictionary<int, int> rank, List<int> targets, int incomingR, bool junkOk, out string why)
		{
			why = "";
			// 优先顶掉快捷栏里被当前角色 ban 的武器，或邪恶 Boss 后严格锁职业时的跨职业主武器
			bool strict = StrictClassActive(p);
			for (int i = 0; i < 10; i++)
			{
				var it = p.inventory[i];
				if (it == null || it.IsAir || it.favorited || IsUniversalUtility(it)) continue;
				if (IsBanned(p, it.type)) return i;
				if (strict && IsCatalogWeaponOrTool(it) && !MyRank(it.type, out _) && PreferIndex(p, it.type) == int.MaxValue && WeaponRotation.OnlyItem != it.type)
					return i;
			}
			int worst = -1, worstR = -1, worse = -1, worseR = incomingR;
			for (int i = 0; i < 10; i++)
			{
				var it = p.inventory[i];
				if (it == null || it.IsAir) continue;
				int prefIdx = PreferIndex(p, it.type);
				int r;
				if (prefIdx < int.MaxValue) r = -10000 + prefIdx;
				else if (!MyRank(it.type, out r)) continue;
				if (WeaponRotation.OnlyItem > 0 && it.type == WeaponRotation.OnlyItem) continue;
				// 召唤杖/哨兵杖/黄金雨/雨云魔杖是专门用途,不当"排得靠后的"顶掉(和 PlaceAction.Special 同一条:那边定了它们不被别的武器挤)。
				// 不跳过的话,魔法职业会把黄金雨、雨云换下去,召唤职业会为了放鞭子把召唤杖换下去
				if (SummonUse.IsSummonTool(it) || DebuffWeapon.Applies(it)) continue;
				// 地狱烙印也是专门用途(举盾格挡,ShieldParry 只认快捷栏里的)。11-20 联机第六天:近战表排第 33,
				// 被新捡的圣骑士锤顶到背包 36,鱼打猪鲨一次盾没举、团灭
				if (ShieldParry.IsShieldItem(it.type)) continue;
				if (!targets.Contains(it.type)) { if (r > worstR) { worstR = r; worst = i; } }
				else if (r > worseR) { worseR = r; worse = i; }
			}
			if (worst >= 0) return worst;
			for (int i = 0; i < 10; i++) if (p.inventory[i] == null || p.inventory[i].IsAir) return i;
			if (worse >= 0) return worse;
			if (junkOk)
				for (int i = 9; i >= 0; i--)
				{
					var it = p.inventory[i];
					// 只挤方块、墙、消耗品、纯材料。魔镜、手机、虫网、钩爪这类有用途的不挤(11-19 测试:挤走了 0 号魔镜)
					bool junk = it.useStyle == 0 || it.consumable || it.createTile >= 0 || it.createWall >= 0;
					if (junk && it.damage <= 0 && it.pick <= 0 && it.axe <= 0 && it.hammer <= 0 && it.fishingPole <= 0 && !SummonUse.IsSummonTool(it)) return i;
				}
			why = junkOk ? "快捷栏全是武器和工具,没有排序更低的本职业武器可顶" : "快捷栏没空格、也没有排得更后的本职业武器可顶(只有第 1 名打架时会挤杂物格)";
			return -1;
		}

		// ───── 读写排序表 ─────

		static string ResolvePath()
		{
			string save = Main.SavePath;
			string leaf = Path.GetFileName(save.TrimEnd('/', '\\'));
			string parent = Path.GetDirectoryName(save.TrimEnd('/', '\\')) ?? save;
			string shared = Path.Combine(parent, "weapon_priority.json");
			// 联机三目录(…\X\Server、ClientA、ClientB,测试布局)共用 X 下那份,主播只改一个文件
			if (leaf is "ClientA" or "ClientB" or "Server") return shared;
			// 直播联机(scripts/mp/start-mp.ps1):鱼的 Client A 用主目录 tModLoader,克的 Client B 在 tModLoader-MP\ClientB。
			// 主目录也归到 tModLoader-MP 那份,两人读同一个文件
			string mp = Path.Combine(parent, "tModLoader-MP");
			if (leaf == "tModLoader" && Directory.Exists(mp)) return Path.Combine(mp, "weapon_priority.json");
			if (File.Exists(shared)) return shared;
			return Path.Combine(save, "AiTerra", "weapon_priority.json");
		}

		public static void EnsureLoaded(bool force = false)
		{
			if (_loaded && !force) return;
			try
			{
				if (!_loaded || force) _path = ResolvePath();
				if (!File.Exists(_path))
				{
					Directory.CreateDirectory(Path.GetDirectoryName(_path));
					File.WriteAllBytes(_path, ModContent.GetInstance<AiTerra>().GetFileBytes("Data/weapon_priority.json"));
				}
				var mt = File.GetLastWriteTimeUtc(_path);
				if (_loaded && mt == _mtime) return;
				Parse(File.ReadAllText(_path, Encoding.UTF8));
				_mtime = mt;
				LoadError = "";
			}
			catch (Exception e)
			{
				// 主播改坏了(少个逗号)就保持上一次读好的,报在 /weapon_priority 里
				LoadError = e.Message;
				if (!_loaded) { _raw.Clear(); _types.Clear(); _rank.Clear(); }
			}
			_loaded = true;
		}

		static void Parse(string text)
		{
			var root = JsonNode.Parse(text, documentOptions: new System.Text.Json.JsonDocumentOptions { CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true }).AsObject();
			var raw = new Dictionary<string, List<string>>();
			foreach (var c in Classes)
			{
				var list = new List<string>();
				if (root[c] is JsonArray arr)
					foreach (var n in arr) if (n != null) list.Add(n is JsonValue v && v.TryGetValue(out string s) ? s : n.ToJsonString());
				raw[c] = list;
			}
			_raw.Clear(); _types.Clear(); _rank.Clear();
			foreach (var c in Classes)
			{
				_raw[c] = raw[c];
				var types = raw[c].Select(ResolveEntry).ToList();
				_types[c] = types;
				_rank[c] = RankDict(types);
			}
			_players.Clear();
			if (root["players"] is JsonObject po)
				foreach (var kv in po)
				{
					string c = Norm(kv.Value?.GetValue<string>() ?? "");
					if (c.Length > 0) _players[kv.Key] = c;
				}
			_prefs.LoadFrom(root["player_prefs"], ResolveEntry);
			if (root["hotbar_keep"] is JsonValue hk && hk.TryGetValue(out int k)) HotbarKeep = Math.Clamp(k, 1, 8);
			Bind();
			_notes = root["说明"]?.DeepClone();
		}

		// 一条:"神圣连弩 | HallowedRepeater | 三王后 | 伤害50"。先认第二段内部名,再认第一段(中文名/英文名/id),也认 "模组名/内部名"
		public static int ResolveEntry(string entry)
		{
			if (IsHeader(entry)) return 0;
			var parts = (entry ?? "").Split('|').Select(s => s.Trim()).Where(s => s.Length > 0).ToArray();
			if (parts.Length == 0) return -1;
			if (parts.Length > 1 && ItemID.Search.TryGetId(parts[1], out int id)) return id;
			if (parts.Length > 1 && parts[1].Contains('/') && HttpServerSystem.ResolveItemNameExact(parts[1]) is int mid and > 0) return mid;   // 11-22:"名字 | Port145/CobWhip" 认第二段的模组名/内部名
			if (ItemID.Search.TryGetId(parts[0], out id)) return id;
			return HttpServerSystem.ResolveItemNameExact(parts[0]);
		}

		// 「—— 游戏末期 ——」这种阶段标题行(— 或 # 开头),不是武器
		public static bool IsHeader(string entry) { var t = (entry ?? "").TrimStart(); return t.Length == 0 || t[0] == '—' || t[0] == '#' || t[0] == '-'; }

		// 名次只数武器:标题行、认不出的不占名次
		static Dictionary<int, int> RankDict(List<int> types)
		{
			var d = new Dictionary<int, int>();
			int n = 0;
			foreach (int t in types) { if (t <= 0) continue; if (!d.ContainsKey(t)) d[t] = n; n++; }
			return d;
		}

		// "远程"/"ranged"/"射手" 都认
		public static string Norm(string c)
		{
			c = (c ?? "").Trim().ToLowerInvariant();
			return c switch
			{
				"melee" or "近战" or "战士" or "warrior" => "melee",
				"yoyo" or "悠悠球" or "悠悠" => "yoyo",
				"ranged" or "远程" or "射手" or "ranger" => "ranged",
				"magic" or "魔法" or "法师" or "mage" => "magic",
				"summon" or "summoner" or "召唤" or "召唤师" => "summon",
				_ => "",
			};
		}

		public static void Save()
		{
			var sb = new StringBuilder("{\n");
			string esc(string s) => System.Text.Json.JsonSerializer.Serialize(s ?? "", new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
			if (_notes != null) sb.Append("  \"说明\": ").Append(_notes.ToJsonString(new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping, WriteIndented = true }).Replace("\n", "\n  ")).Append(",\n");
			sb.Append("  \"players\": {").Append(string.Join(", ", _players.Select(kv => esc(kv.Key) + ": " + esc(kv.Value)))).Append("},\n");
			if (_prefs.HasAny)
				sb.Append("  \"player_prefs\": ").Append(_prefs.ToJsonObject().ToJsonString(new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping, WriteIndented = true }).Replace("\n", "\n  ")).Append(",\n");
			sb.Append("  \"hotbar_keep\": ").Append(HotbarKeep).Append(",\n");
			for (int ci = 0; ci < Classes.Length; ci++)
			{
				var c = Classes[ci];
				sb.Append("  \"").Append(c).Append("\": [\n");
				var list = _raw.TryGetValue(c, out var l) ? l : new List<string>();
				for (int i = 0; i < list.Count; i++) sb.Append("    ").Append(esc(list[i])).Append(i < list.Count - 1 ? ",\n" : "\n");
				sb.Append("  ]").Append(ci < Classes.Length - 1 ? ",\n" : "\n");
			}
			sb.Append("}\n");
			File.WriteAllText(_path, sb.ToString(), new UTF8Encoding(false));
			_mtime = File.GetLastWriteTimeUtc(_path);
		}

		public static void SetClass(string playerName, string cls)
		{
			EnsureLoaded();
			if (cls.Length == 0) _players.Remove(playerName); else _players[playerName] = cls;
			Save();
			Bind();
		}

		public static void PreferItem(string playerName, int type)
		{
			EnsureLoaded();
			if (string.IsNullOrWhiteSpace(playerName) || type <= 0) return;
			_prefs.Prefer(playerName, type, EntryText(type));
			Save();
			MarkPending();
		}

		public static bool UnpreferItem(string playerName, int type)
		{
			EnsureLoaded();
			bool ok = _prefs.Unprefer(playerName, type);
			if (ok) { Save(); MarkPending(); }
			return ok;
		}

		public static void BanItem(string playerName, int type)
		{
			EnsureLoaded();
			if (string.IsNullOrWhiteSpace(playerName) || type <= 0) return;
			_prefs.Ban(playerName, type, EntryText(type));
			if (WeaponRotation.OnlyItem == type && string.Equals(playerName, Main.LocalPlayer?.name, StringComparison.OrdinalIgnoreCase))
				WeaponRotation.OnlyItem = 0;
			Save();
			MarkPending();
		}

		public static bool UnbanItem(string playerName, int type)
		{
			EnsureLoaded();
			bool ok = _prefs.Unban(playerName, type);
			if (ok) { Save(); MarkPending(); }
			return ok;
		}

		public static void ClearPlayerPrefs(string playerName)
		{
			EnsureLoaded();
			_prefs.ClearPlayer(playerName);
			Save();
			MarkPending();
		}

		// 把 type 挪到 cls 表的第 to 名(1 起);不在表里就插进去
		public static bool Move(string cls, int type, int to, out string why)
		{
			EnsureLoaded();
			why = "";
			if (!_raw.TryGetValue(cls, out var raw)) { why = "unknown_class"; return false; }
			var types = _types[cls];
			int at = types.IndexOf(type);
			string entry;
			if (at >= 0) { entry = raw[at]; raw.RemoveAt(at); types.RemoveAt(at); }
			else entry = EntryText(type);
			// to 是第几把武器(标题行不数):插在现在第 to 把的前面,超出就放最后
			int idx = raw.Count, seen = 0;
			for (int i = 0; i < types.Count; i++) if (types[i] > 0 && ++seen == Math.Max(1, to)) { idx = i; break; }
			raw.Insert(idx, entry); types.Insert(idx, type);
			_rank[cls] = RankDict(types);
			Save();
			Bind();
			return true;
		}

		static string EntryText(int type)
		{
			var it = ContentSamples.ItemsByType.TryGetValue(type, out var s) ? s : null;
			string key = type < ItemID.Count ? ItemID.Search.GetName(type) : ItemLoader.GetItem(type) is { } mi ? mi.Mod.Name + "/" + mi.Name : type.ToString();
			return $"{Lang.GetItemNameValue(type)} | {key} | ? | 伤害{it?.damage ?? 0}";
		}

		public static List<(int rank, int type, string entry)> ListOf(string cls)
		{
			EnsureLoaded();
			var res = new List<(int, int, string)>();
			if (!_raw.TryGetValue(cls, out var raw)) return res;
			int n = 0;
			for (int i = 0; i < raw.Count; i++) res.Add((_types[cls][i] > 0 ? ++n : 0, _types[cls][i], raw[i]));
			return res;
		}

		public static Dictionary<string, string> Players { get { EnsureLoaded(); return new Dictionary<string, string>(_players); } }

		// ───── 分类(给 /weapon_catalog 和文档用) ─────

		public static string ClassOfItem(Item it)
		{
			var dc = it.DamageType;
			if (dc == DamageClass.Summon || dc == DamageClass.SummonMeleeSpeed) return "summon";
			if (dc == DamageClass.MagicSummonHybrid || dc == DamageClass.Magic) return "magic";
			if (dc == DamageClass.Melee || dc == DamageClass.MeleeNoSpeed) return "melee";
			if (dc == DamageClass.Ranged || dc == DamageClass.Throwing) return "ranged";
			if (it.CountsAsClass(DamageClass.Summon)) return "summon";
			if (it.CountsAsClass(DamageClass.Magic)) return "magic";
			if (it.CountsAsClass(DamageClass.Melee)) return "melee";
			if (it.CountsAsClass(DamageClass.Ranged)) return "ranged";
			return "";
		}

		public static string SubOf(Item it)
		{
			ContentSamples.ProjectilesByType.TryGetValue(it.shoot, out var pr);
			switch (ClassOfItem(it))
			{
				case "summon":
					if (SummonUse.IsSentryStaff(it)) return "哨兵杖";
					if (SummonUse.IsMinionStaff(it)) return "召唤杖";
					if (it.shoot > 0 && ProjectileID.Sets.IsAWhip[it.shoot]) return "鞭子";
					return "其他召唤";
				case "ranged":
					if (it.consumable) return "投掷(消耗品)";
					if (it.useAmmo == AmmoID.Bullet) return "枪";
					if (it.useAmmo == AmmoID.Arrow) return "弓/弩";
					if (it.useAmmo == AmmoID.Rocket) return "发射器";
					if (it.useAmmo == AmmoID.Dart) return "吹管/飞镖";
					if (it.useAmmo == AmmoID.Gel) return "喷火器";
					return "其他远程";
				case "magic":
					if (Item.staff[it.type]) return "法杖";
					if (it.useStyle == ItemUseStyleID.Swing || !it.noMelee) return "魔杖(挥动)";
					return "魔法枪/书/其他";
				case "melee":
					if (it.consumable) return "投掷(消耗品)";
					if (ItemID.Sets.Yoyo[it.type]) return "悠悠球";
					if (pr != null && pr.aiStyle == ProjAIStyleID.Boomerang) return "回旋镖";
					if (pr != null && (pr.aiStyle == ProjAIStyleID.Flail || it.type is ItemID.Flairon or ItemID.DripplerFlail or ItemID.FlowerPow or ItemID.Mace or ItemID.FlamingMace)) return "链球";
					if (pr != null && pr.aiStyle == ProjAIStyleID.Spear) return "矛";
					if (it.useStyle == ItemUseStyleID.Rapier) return "短剑";
					if (WeaponRotation.IsSlash(it)) return "斩击剑";
					if (it.useStyle == ItemUseStyleID.Swing && !it.noMelee) return it.shoot > 0 ? "剑(带弹幕)" : "剑";
					return "其他近战";
			}
			return "";
		}

		public static bool IsCatalogWeapon(Item it)
		{
			if (it == null || it.type <= 0 || it.damage <= 0 || it.useStyle == 0 || it.ammo > 0) return false;
			if (it.pick > 0 || it.axe > 0 || it.hammer > 0 || it.fishingPole > 0 || it.accessory || it.createTile >= 0) return false;
			if (it.type < ItemID.Count && ItemID.Sets.Deprecated[it.type]) return false;
			return ClassOfItem(it).Length > 0;
		}

		// 第一条做出它的配方用到哪些材料(内部名),离线判阶段用
		static string Ingredients(int t)
		{
			for (int r = 0; r < Recipe.numRecipes; r++)
			{
				var rc = Main.recipe[r];
				if (rc?.createItem == null || rc.createItem.type != t) continue;
				return string.Join(",", rc.requiredItem.Where(i => i != null && !i.IsAir && i.type < ItemID.Count).Select(i => "\"" + ItemID.Search.GetName(i.type) + "\""));
			}
			return "";
		}

		// 全部原版武器写到 AiTerraLogs/weapon_catalog.json(中文名用游戏当前语言)
		public static string DumpCatalog()
		{
			string esc(string s) => (s ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"");
			var sb = new StringBuilder("[\n");
			int n = 0;
			for (int t = 1; t < ItemID.Count; t++)
			{
				if (!ContentSamples.ItemsByType.TryGetValue(t, out var it) || !IsCatalogWeapon(it)) continue;
				if (n++ > 0) sb.Append(",\n");
				sb.Append($"{{\"id\":{t},\"key\":\"{esc(ItemID.Search.GetName(t))}\",\"name\":\"{esc(Lang.GetItemNameValue(t))}\",\"class\":\"{ClassOfItem(it)}\",\"sub\":\"{SubOf(it)}\",\"damage\":{it.damage},\"useTime\":{it.useTime},\"useAnimation\":{it.useAnimation},\"reuseDelay\":{it.reuseDelay},\"crit\":{it.crit},\"knockBack\":{it.knockBack:0.##},\"mana\":{it.mana},\"rare\":{it.rare},\"value\":{it.value},\"consumable\":{(it.consumable ? "true" : "false")},\"useAmmo\":{it.useAmmo},\"shoot\":{it.shoot},\"channel\":{(it.channel ? "true" : "false")},\"ingredients\":[{Ingredients(t)}]}}");
			}
			sb.Append("\n]\n");
			string dir = LogRoot.Root;
			Directory.CreateDirectory(dir);
			string path = Path.Combine(dir, "weapon_catalog.json");
			File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
			return $"{{\"ok\":true,\"count\":{n},\"path\":\"{esc(path)}\"}}";
		}
	}

	// 进世界读一次表、绑定本机角色;之后每帧只看一个 bool:拿到了本职业表里的武器(_pending)才在空闲时扫一遍背包
	public class WeaponPrioritySystem : ModSystem
	{
		public override void OnWorldLoad() => WeaponPriority.NeedBind = true;

		public override void PostUpdateEverything()
		{
			if (Main.dedServ || Main.gameMenu) return;
			var p = Main.LocalPlayer;
			if (p == null || !p.active) return;
			if (WeaponPriority.NeedBind) WeaponPriority.KeepInHotbar(p, combat: false);   // 里面先读表绑定
			if (!WeaponPriority.Pending || Main.GameUpdateCount % 15 != 7) return;
			if (p.dead || !Combat.Enabled || p.itemAnimation > 0 || p.channel || !Main.mouseItem.IsAir) return;
			WeaponPriority.KeepInHotbar(p, combat: false);
		}
	}

	// 拿到东西的那一刻:捡起来(含开宝藏袋、队友扔的)、合成、购买(原版和 BotShop 都走 OnCreated)。只把 item 交给 Gained 看一眼
	public class WeaponPriorityItem : GlobalItem
	{
		public override bool OnPickup(Item item, Player player) { WeaponPriority.Gained(item, player); return true; }
		// 12-07 K3:配方合成、购买算"自己做/买的",见 Gained 的 fresh
		public override void OnCreated(Item item, ItemCreationContext context) { if (!Main.dedServ) WeaponPriority.Gained(item, Main.LocalPlayer, context is RecipeItemCreationContext or BuyItemCreationContext); }
	}
}
