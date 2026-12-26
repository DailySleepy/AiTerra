using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【弹药与蓝药看门狗】(复用 AutoCoinBank 的分级范式):
	//   · 监控角色当前在用武器(热键栏 + 本职业/主力武器)所需的全部 useAmmo 弹药类型(持有对应无尽袋自动豁免)以及纯魔力药水;
	//   · 零位移自动兜底:背包低于预警线、虚空袋里有存货且当前空闲时,自动从虚空袋拉取补齐;
	//   · 仍低于预警/告急线且非 boss 战时,推 supply_low 紧急事件(带家箱存货、可购 NPC、可合成线索),由 Agent 自主决策补货;
	//   · 同时为 BossPrecheck、Situation、HomeStash 顺手补给、StateSerializer(/state)提供统一口径。
	public static class SupplyWatch
	{
		public static bool Enabled = true;

		const int CheckEvery = 60;
		const int WarnCooldownTicks = 60 * 60 * 5;   // 普通预警 5 分钟冷却
		const int CritCooldownTicks = 60 * 60 * 2;   // 告急/断粮 2 分钟冷却
		const int BagPullRetryTicks = 60 * 30;       // 虚空袋拉取失败后歇 30 秒

		public static int AmmoWarn => Main.hardMode ? 300 : 150;
		public static int AmmoCrit => Main.hardMode ? 60 : 30;
		public static int AmmoHomeTarget => Main.hardMode ? 800 : 400;
		public static int AmmoBossMin => Main.hardMode ? 500 : 250;

		public static int ManaWarn => Main.hardMode ? 20 : 10;
		public static int ManaCrit => Main.hardMode ? 4 : 2;
		public static int ManaHomeTarget => Main.hardMode ? 40 : 25;
		public static int ManaBossMin => Main.hardMode ? 20 : 10;

		public readonly struct NeedItem
		{
			public readonly string Key;      // "ammo:<id>" 或 "mana"
			public readonly string Kind;     // "ammo" 或 "mana"
			public readonly int AmmoId;      // >0 时为 AmmoID
			public readonly string Label;    // 箭 / 子弹 / 火箭 / 纯魔力药水
			public readonly string Weapon;   // 代表武器名
			public readonly int InInv;       // 主背包 + 弹药栏 0~57
			public readonly int InBag;       // 虚空袋
			public readonly int Total;       // InInv + InBag
			public readonly int Warn;
			public readonly int Crit;
			public readonly int HomeTarget;
			public readonly int BossMin;
			public readonly bool Infinite;

			public NeedItem(string key, string kind, int ammoId, string label, string weapon,
				int inInv, int inBag, int warn, int crit, int homeTarget, int bossMin, bool infinite)
			{
				Key = key; Kind = kind; AmmoId = ammoId; Label = label; Weapon = weapon;
				InInv = inInv; InBag = inBag; Total = inInv + inBag;
				Warn = warn; Crit = crit; HomeTarget = homeTarget; BossMin = bossMin; Infinite = infinite;
			}
		}

		static int _check, _bagCool;
		static string _world = "";
		static readonly Dictionary<string, (uint tick, bool crit)> _notified = new();
		static bool _manaEmptyFlag;

		public static void Reset()
		{
			_notified.Clear();
			_bagCool = 0;
			_manaEmptyFlag = false;
		}

		// Combat.DrinkMana 发现背包和虚空袋里没有纯蓝药时立刻标记,下一轮扫描优先检查
		public static void NotifyManaEmpty(Player p)
		{
			if (p != null && p.whoAmI == Main.myPlayer) _manaEmptyFlag = true;
		}

		public static string AmmoLabel(int useAmmo)
		{
			if (useAmmo == AmmoID.Arrow) return "箭";
			if (useAmmo == AmmoID.Bullet) return "子弹";
			if (useAmmo == AmmoID.Rocket) return "火箭";
			if (useAmmo == AmmoID.Dart) return "飞镖";
			if (useAmmo == AmmoID.Gel) return "凝胶";
			if (useAmmo == AmmoID.FallenStar) return "坠星";
			if (useAmmo == AmmoID.Snowball) return "雪球";
			if (useAmmo == AmmoID.Sand) return "沙块";
			if (useAmmo == AmmoID.Stake) return "尖桩";
			if (useAmmo == AmmoID.CandyCorn) return "玉米糖";
			if (useAmmo == AmmoID.StyngerBolt) return "毒刺矢";
			if (useAmmo == AmmoID.NailFriendly) return "钉子";
			if (useAmmo == AmmoID.Flare) return "照明弹";
			if (useAmmo == AmmoID.JackOLantern) return "爆炸杰克南瓜灯";
			string n = useAmmo > 0 && useAmmo < ItemLoader.ItemCount ? Lang.GetItemNameValue(useAmmo) : "";
			return string.IsNullOrWhiteSpace(n) ? $"弹药({useAmmo})" : n;
		}

		static bool IsTrackedWeapon(Item it)
		{
			if (it == null || it.IsAir || it.damage <= 0 || it.useStyle == ItemUseStyleID.None || it.ammo > 0 || it.consumable) return false;
			if (SummonUse.IsSummonTool(it)) return false;
			bool tool = it.pick != 0 || it.axe != 0 || it.hammer != 0;
			return !tool || Port145Weapons.ToolWeapon(it.type);
		}

		static bool IsMagicWeapon(Item it) =>
			it != null && !it.IsAir && it.mana > 0 && it.DamageType != null && it.DamageType.CountsAsClass(DamageClass.Magic);

		static List<Item> ActiveWeapons(Player p)
		{
			var list = new List<Item>();
			if (p == null) return list;
			string cls = WeaponPriority.ClassOf(p);
			bool hasClass = !string.IsNullOrEmpty(cls);
			for (int i = 0; i < 50 && i < p.inventory.Length; i++)
			{
				var it = p.inventory[i];
				if (!IsTrackedWeapon(it)) continue;
				if (i < 10) { list.Add(it); continue; }
				if (hasClass)
				{
					if (KeepList.ClassTableWeapon(p, it)) list.Add(it);
					else if (KeepList.InUseWeapon(p, it) && MatchesClass(it, cls)) list.Add(it);
				}
				else if (KeepList.InUseWeapon(p, it)) list.Add(it);
			}
			return list;
		}

		static bool MatchesClass(Item it, string cls)
		{
			if (it.DamageType == null) return false;
			return cls switch
			{
				"ranged" => it.DamageType.CountsAsClass(DamageClass.Ranged),
				"magic" => it.DamageType.CountsAsClass(DamageClass.Magic),
				"melee" or "yoyo" => it.DamageType.CountsAsClass(DamageClass.Melee),
				"summon" => it.DamageType.CountsAsClass(DamageClass.Summon) || it.DamageType.CountsAsClass(DamageClass.SummonMeleeSpeed),
				_ => false,
			};
		}

		static bool HasInfiniteAmmo(Player p, int useAmmo)
		{
			bool Match(Item it) => it != null && !it.IsAir && it.stack > 0 && it.ammo == useAmmo && !it.notAmmo && !it.consumable;
			for (int i = 0; i < 58 && i < p.inventory.Length; i++) if (Match(p.inventory[i])) return true;
			if (VoidBag.Has(p) && p.bank4?.item != null)
				foreach (var it in p.bank4.item) if (Match(it)) return true;
			return false;
		}

		static (int inv, int bag) CountAmmo(Player p, int useAmmo)
		{
			bool Match(Item it) => it != null && !it.IsAir && it.stack > 0 && it.ammo == useAmmo && !it.notAmmo && it.consumable;
			int inv = 0, bag = 0;
			for (int i = 0; i < 58 && i < p.inventory.Length; i++) if (Match(p.inventory[i])) inv += p.inventory[i].stack;
			if (VoidBag.Has(p) && p.bank4?.item != null)
				foreach (var it in p.bank4.item) if (Match(it)) bag += it.stack;
			return (inv, bag);
		}

		static (int inv, int bag) CountPureMana(Player p)
		{
			int inv = 0, bag = 0;
			for (int i = 0; i < 58 && i < p.inventory.Length; i++) if (Combat.IsPureManaPotion(p.inventory[i])) inv += p.inventory[i].stack;
			if (VoidBag.Has(p) && p.bank4?.item != null)
				foreach (var it in p.bank4.item) if (Combat.IsPureManaPotion(it)) bag += it.stack;
			return (inv, bag);
		}

		public static List<NeedItem> Inspect(Player p)
		{
			var res = new List<NeedItem>();
			if (p == null || !p.active) return res;
			var weapons = ActiveWeapons(p);

			// 1. 全部在用武器的所有弹药类型(排除环境改造溶液与钱币)
			var ammoWeapons = new Dictionary<int, Item>();
			foreach (var w in weapons)
			{
				if (w.useAmmo <= 0 || w.useAmmo == AmmoID.Solution || w.useAmmo == AmmoID.Coin) continue;
				if (!ammoWeapons.TryGetValue(w.useAmmo, out var prev) || w.damage > prev.damage) ammoWeapons[w.useAmmo] = w;
			}
			foreach (var kv in ammoWeapons)
			{
				int ammoId = kv.Key;
				bool inf = HasInfiniteAmmo(p, ammoId);
				var (inv, bag) = inf ? (9999, 0) : CountAmmo(p, ammoId);
				res.Add(new NeedItem($"ammo:{ammoId}", "ammo", ammoId, AmmoLabel(ammoId), kv.Value.Name,
					inv, bag, AmmoWarn, AmmoCrit, AmmoHomeTarget, AmmoBossMin, inf));
			}

			// 2. 纯魔力药水(法师职业或在用武器包含耗蓝魔法武器)
			string cls = WeaponPriority.ClassOf(p);
			var magicW = weapons.Where(IsMagicWeapon).OrderByDescending(w => w.damage).FirstOrDefault();
			if (cls == "magic" || magicW != null)
			{
				var (inv, bag) = CountPureMana(p);
				string wName = magicW != null ? magicW.Name : "魔法武器";
				res.Add(new NeedItem("mana", "mana", 0, "纯魔力药水", wName,
					inv, bag, ManaWarn, ManaCrit, ManaHomeTarget, ManaBossMin, false));
			}
			return res;
		}

		static bool Busy(Player p)
		{
			if (VoidBag.IsRunning || PetBank.IsRunning || HomeStash.IsRunning || Stash.IsRunning) return true;
			if (ReforgeJob.IsRunning || SellJob.IsRunning || Recall.IsRunning || WorldSwitch.IsRunning) return true;
			if (Combat.HoldsHand || HomeStash.LiveBoss() != null) return true;
			if (p.itemAnimation > 0 || ItemUseCoordinator.IsActive || MineCoordinator.IsActive || PlaceAction.IsRunning || PlaceAnywhere.IsRunning) return true;
			if (p.talkNPC != -1 || p.chest != -1 || BotShop.IsOpen()) return true;
			return false;
		}

		public static void Tick()
		{
			if (!Enabled) return;
			string w = Main.worldName ?? "";
			if (_world != w) { _world = w; Reset(); }
			if (_bagCool > 0) _bagCool--;
			if (++_check < CheckEvery && !_manaEmptyFlag) return;
			_check = 0;
			bool manaUrgent = _manaEmptyFlag;
			_manaEmptyFlag = false;

			var p = Main.LocalPlayer;
			if (Main.gameMenu || p == null || !p.active || p.dead) return;
			var items = Inspect(p);
			if (items.Count == 0) return;

			// 路径 1:背包不足但虚空袋有存货 → 零位移自动拉取(仅在空闲时)
			if (_bagCool <= 0 && VoidBag.Has(p) && !Busy(p) && ThrowItems.FreeSlots() > 0)
			{
				var pull = new Dictionary<int, int>();
				foreach (var n in items)
				{
					if (n.Infinite || n.InInv >= n.Warn || n.InBag <= 0) continue;
					int want = Math.Max(n.Warn - n.InInv, n.HomeTarget - n.InInv);
					CollectFromVoidBag(p, n, want, pull);
				}
				if (pull.Count > 0)
				{
					if (VoidBag.Start("withdraw", "", 0, "", out string vwhy, pull))
					{
						string desc = string.Join("、", pull.Select(kv => $"{Lang.GetItemNameValue(kv.Key)}x{kv.Value}"));
						DiagLog.Write($"[supply-watch] 背包补给不足,自动从虚空袋取 {desc}");
						return;
					}
					_bagCool = BagPullRetryTicks;
					DiagLog.Write($"[supply-watch] 虚空袋有补给但没取成:{vwhy}");
				}
			}

			// 路径 2:背包+虚空袋合计仍低于预警线 → 推 supply_low 紧急事件(boss 战期间不打断)
			if (HomeStash.LiveBoss() != null) return;
			uint now = Main.GameUpdateCount;
			foreach (var n in items)
			{
				if (n.Infinite || n.Total >= n.Warn)
				{
					_notified.Remove(n.Key);
					continue;
				}
				bool crit = n.Total <= n.Crit || (manaUrgent && n.Kind == "mana" && n.Total == 0);
				if (_notified.TryGetValue(n.Key, out var prev))
				{
					uint gap = now - prev.tick;
					bool escalated = crit && !prev.crit;
					int cool = crit ? CritCooldownTicks : WarnCooldownTicks;
					if (!escalated && gap < cool) continue;
				}
				_notified[n.Key] = (now, crit);
				EmitLow(p, n, crit);
			}
		}

		static void CollectFromVoidBag(Player p, NeedItem n, int want, Dictionary<int, int> pull)
		{
			if (p.bank4?.item == null || want <= 0) return;
			var candidates = p.bank4.item
				.Where(it => it != null && !it.IsAir && it.stack > 0 && MatchesNeed(n, it))
				.OrderByDescending(it => n.Kind == "mana" ? it.healMana : it.damage)
				.ThenByDescending(it => it.stack);
			foreach (var it in candidates)
			{
				if (want <= 0) break;
				int take = Math.Min(want, it.stack);
				pull[it.type] = pull.GetValueOrDefault(it.type) + take;
				want -= take;
			}
		}

		static bool MatchesNeed(NeedItem n, Item it) =>
			n.Kind == "mana"
				? Combat.IsPureManaPotion(it)
				: it != null && !it.IsAir && it.stack > 0 && it.ammo == n.AmmoId && !it.notAmmo && it.consumable;

		static long TotalMoney(Player p)
		{
			long sum = 0;
			try
			{
				sum += Utils.CoinsCount(out _, p.inventory);
				foreach (var ch in new[] { p.bank, p.bank2, p.bank3, p.bank4 })
					if (ch?.item != null) sum += Utils.CoinsCount(out _, ch.item);
			}
			catch { }
			return sum;
		}

		static string BuildHint(Player p, NeedItem n, out int homeChestCount)
		{
			var tips = new List<string>();
			homeChestCount = StashLedger.CountWhere(p, it => MatchesNeed(n, it), out string topName, out var nearest);
			if (homeChestCount > 0 && nearest is { } loc)
				tips.Add($"家里箱子有 {homeChestCount}（如 {topName}，最近({loc.x},{loc.y})），可 tb_stash 顺手取或 tb_stash_take");

			string shopTip = ShopTip(n);
			if (shopTip.Length > 0) tips.Add(shopTip);

			string craftTip = CraftTip(p, n);
			if (craftTip.Length > 0) tips.Add(craftTip);

			long coins = TotalMoney(p);
			if (shopTip.Length > 0) tips.Add($"当前余额 {ReforgeJob.Money(coins)}");
			if (Main.netMode == NetmodeID.MultiplayerClient) tips.Add("联机也可 /need 向队友要");
			return tips.Count > 0 ? string.Join("；", tips) : "注意尽快补充";
		}

		static string ShopTip(NeedItem n)
		{
			if (n.Kind == "mana")
			{
				if (Main.hardMode && NPC.AnyNPCs(NPCID.Wizard)) return "巫师在家卖强效魔力药水（tb_buy）";
				if (NPC.AnyNPCs(NPCID.Merchant)) return "商人在家卖弱效魔力药水（tb_buy）";
				return "商人/巫师未入住";
			}
			if (n.AmmoId == AmmoID.Arrow)
				return NPC.AnyNPCs(NPCID.Merchant) ? "商人在家卖木箭（tb_buy）" : "";
			if (n.AmmoId == AmmoID.Bullet)
				return NPC.AnyNPCs(NPCID.ArmsDealer) ? "军火商在家卖火枪子弹（tb_buy）" : "";
			if (n.AmmoId == AmmoID.Rocket)
				return NPC.AnyNPCs(NPCID.Cyborg) ? "机器侠在家卖火箭一型（tb_buy）" : "";
			if (n.AmmoId == AmmoID.Flare)
				return NPC.AnyNPCs(NPCID.Merchant) ? "商人在家卖照明弹（tb_buy）" : "";
			if (n.AmmoId == AmmoID.StyngerBolt || n.AmmoId == AmmoID.CandyCorn || n.AmmoId == AmmoID.Stake || n.AmmoId == AmmoID.JackOLantern)
				return NPC.AnyNPCs(NPCID.ArmsDealer) ? "持有对应武器时军火商卖弹药（tb_buy）" : "";
			return "";
		}

		static string CraftTip(Player p, NeedItem n)
		{
			int[] ids = n.Kind == "mana"
				? new int[] { ItemID.SuperManaPotion, ItemID.GreaterManaPotion, ItemID.ManaPotion }
				: n.AmmoId == AmmoID.Arrow
					? new int[] { ItemID.HolyArrow, ItemID.HellfireArrow, ItemID.JestersArrow, ItemID.FrostburnArrow, ItemID.FlamingArrow, ItemID.WoodenArrow }
					: n.AmmoId == AmmoID.Bullet
						? new int[] { ItemID.ChlorophyteBullet, ItemID.CrystalBullet, ItemID.IchorBullet, ItemID.CursedBullet, ItemID.MeteorShot, ItemID.SilverBullet }
						: n.AmmoId == AmmoID.Dart
							? new int[] { ItemID.CrystalDart, ItemID.IchorDart, ItemID.CursedDart }
							: Array.Empty<int>();
			var can = new List<string>();
			foreach (int id in ids)
			{
				var c = BuffTable.CraftOf(p, id);
				if (c.Exists && c.CanMake > 0) can.Add($"{Lang.GetItemNameValue(id)}(可合{c.CanMake}批)");
				if (can.Count >= 2) break;
			}
			return can.Count > 0 ? $"身上材料现可合：{string.Join("、", can)}（tb_craft）" : "";
		}

		static void EmitLow(Player p, NeedItem n, bool crit)
		{
			string hint = BuildHint(p, n, out int chestCount);
			string level = crit ? (n.Total == 0 ? "断粮" : "告急") : "偏低";
			string unit = n.Kind == "mana" ? "瓶" : "发";
			DiagLog.Write($"[supply-watch] {n.Label}{level}({n.Weapon}): 身上{n.Total}{unit}(预警线{n.Warn}) — {hint}");
			EventBus.Emit("supply_low",
				"{\"kind\":\"" + n.Kind
				+ "\",\"ammo_id\":" + n.AmmoId
				+ ",\"label\":\"" + HttpServerSystem.JsonEscPublic(n.Label)
				+ "\",\"weapon\":\"" + HttpServerSystem.JsonEscPublic(n.Weapon)
				+ "\",\"count\":" + n.Total
				+ ",\"in_inv\":" + n.InInv
				+ ",\"in_bag\":" + n.InBag
				+ ",\"threshold\":" + n.Warn
				+ ",\"critical\":" + (crit ? "true" : "false")
				+ ",\"home_chest_count\":" + chestCount
				+ ",\"hint\":\"" + HttpServerSystem.JsonEscPublic(hint) + "\"}");
		}

		// ── 给 BossPrecheck 复用 ──
		public static List<string> PrecheckWarnings(Player p)
		{
			var w = new List<string>();
			foreach (var n in Inspect(p))
			{
				if (n.Infinite || n.Total >= n.BossMin) continue;
				string unit = n.Kind == "mana" ? "瓶" : "发";
				string code = n.Kind == "mana" ? "low_mana_potion" : "low_ammo";
				string hint = BuildHint(p, n, out _);
				w.Add($"{code}: {n.Weapon} 所需{n.Label}仅剩 {n.Total} {unit}（Boss 战建议 ≥{n.BossMin} {unit}）。{hint}");
			}
			return w;
		}

		// ── 给 Situation 复用 ──
		public static string SituationNotice(Player p)
		{
			var low = Inspect(p).Where(n => !n.Infinite && n.Total < n.Warn).ToList();
			if (low.Count == 0) return "";
			var parts = low.Select(n =>
			{
				string unit = n.Kind == "mana" ? "瓶" : "发";
				string shop = ShopTip(n);
				return $"{n.Weapon}所需{n.Label}仅剩{n.Total}{unit}(线{n.Warn}{(shop.Length > 0 ? ";" + shop : "")})";
			});
			return "补给不足:" + string.Join(" / ", parts);
		}

		// ── 给 HomeStash 收尾顺手从家里箱子补取缺口弹药/蓝药 ──
		public static bool HasHomeChestStock(Player p, int radius)
		{
			if (p == null || !p.active) return false;
			var lacks = Inspect(p).Where(n => !n.Infinite && n.InInv < n.HomeTarget).ToList();
			if (lacks.Count == 0) return false;
			int px = (int)(p.Center.X / 16f), py = (int)(p.Bottom.Y / 16f);
			for (int i = 0; i < Main.maxChests; i++)
			{
				var ch = Main.chest[i];
				if (ch?.item == null) continue;
				if (Math.Max(Math.Abs(ch.x - px), Math.Abs(ch.y - py)) > radius) continue;
				if (Chest.IsLocked(ch.x, ch.y)) continue;
				foreach (var it in ch.item.Take(40))
				{
					if (it == null || it.IsAir || it.stack <= 0) continue;
					if (lacks.Any(n => MatchesNeed(n, it))) return true;
				}
			}
			return false;
		}

		// 动态判定当前还缺的弹药/蓝药:背包补到 HomeTarget 就停,不把家箱全搬空
		public static Func<Player, Item, bool> HomeRestockPick(Player p)
		{
			var targets = Inspect(p).Where(n => !n.Infinite && n.InInv < n.HomeTarget).ToList();
			return (pl, it) =>
			{
				if (pl == null || it == null || it.IsAir || it.stack <= 0) return false;
				foreach (var n in targets)
				{
					if (!MatchesNeed(n, it)) continue;
					int have = n.Kind == "mana" ? CountPureMana(pl).inv : CountAmmo(pl, n.AmmoId).inv;
					if (have < n.HomeTarget) return true;
				}
				return false;
			};
		}

		// ── 给 StateSerializer (/state -> player.supplies) 供 tb_observe 展示 ──
		public static string StateJson(Player p)
		{
			var items = Inspect(p);
			if (items.Count == 0) return "[]";
			var sb = new StringBuilder("[");
			for (int i = 0; i < items.Count; i++)
			{
				var n = items[i];
				if (i > 0) sb.Append(',');
				sb.Append("{\"kind\":\"").Append(n.Kind)
				  .Append("\",\"ammo_id\":").Append(n.AmmoId)
				  .Append(",\"label\":\"").Append(HttpServerSystem.JsonEscPublic(n.Label))
				  .Append("\",\"weapon\":\"").Append(HttpServerSystem.JsonEscPublic(n.Weapon))
				  .Append("\",\"count\":").Append(n.Total)
				  .Append(",\"warn\":").Append(n.Warn)
				  .Append(",\"infinite\":").Append(n.Infinite ? "true" : "false")
				  .Append(",\"low\":").Append(!n.Infinite && n.Total < n.Warn ? "true" : "false")
				  .Append('}');
			}
			return sb.Append(']').ToString();
		}
	}
}
