using Terraria;
using Terraria.ID;

namespace AiTerra
{
	// 【背包/仓库出售策略】(11-15 主播:"所有的'更好的体验模组'中的魔杖都可以售卖,以及所有的宠物,矿车,还有时装和淘汰的工具,护甲。
	// 至于坐骑,不能飞的坐骑全部卖掉"; 后来又加"各种纪念章")。存箱前也先按这个卖(Stash.Start sellFirst)。/sell {"policy":true} 按这里挑货(收藏的、手上拿着的、装备栏里的不动)。
	// Why 返回卖它的理由,不在策略里返回 null
	public static class SellPolicy
	{
		// 从箱子里挑要取出来卖的:策略里要卖、商人收(value>0)、不是 AiTerra 自己的
		public static bool Sellable(Player p, Item it) =>
			it != null && !it.IsAir && it.value > 0 && it.ModItem?.Mod?.Name != "AiTerra" && Why(p, it) != null;

		// 【12-07 修 12-06 克 K1:出售策略默认不卖护甲和武器】克把叶绿套给了主播,背包里备用的神圣三件在存箱途中被当"淘汰的护甲"卖给了油漆工
		// (身上穿着防御更高的,神圣那套稀有度比身上低,FullNewSet 不保)。现在:
		//   · 武器(有伤害、不是镐斧锤钓竿的)出售策略一律不卖,要卖得 /sell {"items":[...]} 点名;
		//   · 护甲默认不卖。ArmorAuto(/sell {"armor_auto":true} 打开,不存盘)或这一单 /sell {"policy":true,"armor":true} 才按 ObsoleteArmor 的严格规则卖
		public static bool ArmorAuto = false;

		// armor:这一单卖不卖淘汰护甲(null = 跟 ArmorAuto)
		public static string Why(Player p, Item it, bool? armor = null)
		{
			if (it == null || it.IsAir || it.favorited) return null;
			// 武器不卖(12-07 K1):镐斧锤钓竿走下面的"淘汰的工具";弹药、消耗品另算(策略本来也不卖)
			if (it.damage > 0 && it.pick <= 0 && it.axe <= 0 && it.hammer <= 0 && it.fishingPole <= 0 && it.ammo <= 0 && !it.consumable) return null;
			// 回城物品(魔镜一类)、魂/钥匙/boss 召唤物(11-19,见 IsTravel、KeepList.Category)策略一律不卖
			if (IsTravel(it) || KeepList.Category(it) != null) return null;
			// 11-30 传奇档第 22 条:鲸尾结(钓鱼饵,不消耗)不卖
			if (TailFish.IsKnot(it)) return null;
			// 篝火/心灯/水晶球/巴斯特雕像等放置类增益物不卖(11-22,BuffStations:放存钱罐里一直给 buff)
			if (BuffStations.Is(it)) return null;
			// 【合成材料一律不卖】(11-18 联机第四天鱼报:炼好的钛金锭被收走、卖光,少了 14 锭)。
			// 锭、魂、四柱碎片、水晶碎块这些放在最前面挡住,以后策略加了别的条目(比如按模组、按名字)也卖不到它们
			if (IsCraftMaterial(it)) return null;
			// 更好的体验(ImproveGame)的魔杖:名字带"杖"或内部名带 Wand/Staff 的
			if (it.ModItem?.Mod?.Name == "ImproveGame")
			{
				string n = it.Name ?? "", inner = it.ModItem.Name ?? "";
				if (n.Contains("杖") || inner.Contains("Wand") || inner.Contains("Staff")) return "更好的体验的魔杖";
			}
			if (it.buffType > 0 && it.buffType < Main.vanityPet.Length)
			{
				if (Main.vanityPet[it.buffType]) return "宠物";
				if (Main.lightPet[it.buffType])
				{
					// 光宠物栏为空时保留背包里第一格光宠物(天顶/饥荒 DarkGuard 防黑屏扣血需要)
					bool equipped = p.miscEquips != null && p.miscEquips.Length > 1 && p.miscEquips[1] is { IsAir: false };
					if (!equipped && IsFirstLightPetInBag(p, it)) return null;
					return "宠物";
				}
			}
			if (it.mountType >= 0 && it.mountType < MountID.Sets.Cart.Length)
			{
				if (MountID.Sets.Cart[it.mountType]) return "矿车";
				if (Chillet.IsChilletItem(it)) return null;
				var md = it.mountType < Mount.mounts.Length ? Mount.mounts[it.mountType] : null;
				// 史莱姆鞍是水下脱困用的(Oxygen):坐骑栏里没装着它就留着背包这个
				if (it.type == ItemID.SlimySaddle && p.miscEquips[3].type != ItemID.SlimySaddle) return null;
				if (md != null && md.flightTimeMax <= 0 && !md.usesHover) return "不能飞的坐骑";
			}
			if (it.vanity && it.defense <= 0) return "时装";
			// 纪念章(11-15 主播:"各种纪念章,也没用"):渔夫给的鱼标本、boss 纪念章,都是挂墙装饰。内部名 xxxTrophy
			if (it.createTile >= 0)
			{
				string inner = ItemID.Search.ContainsId(it.type) ? ItemID.Search.GetName(it.type) : it.ModItem?.Name ?? "";
				if (inner.EndsWith("Trophy") || (it.Name ?? "").Contains("纪念章")) return "纪念章";
			}
			if (Obsolete(p, it) is { } tool) return tool;
			if ((armor ?? ArmorAuto) && ObsoleteArmor(p, it)) return "淘汰的护甲";
			return null;
		}

		// 背包 0~49 格里第一格光宠物(空栏时只留这 1 个,其余光宠物照常按策略卖)
		static bool IsFirstLightPetInBag(Player p, Item it)
		{
			if (p?.inventory == null) return false;
			int limit = System.Math.Min(50, p.inventory.Length);
			for (int i = 0; i < limit; i++)
			{
				var x = p.inventory[i];
				if (x == null || x.IsAir || x.buffType <= 0 || x.buffType >= Main.lightPet.Length || !Main.lightPet[x.buffType]) continue;
				return ReferenceEquals(x, it);
			}
			return false;
		}

		// 做装备用的材料:锭(放出来是 MetalBars 的都算,含钛金/精金/神圣/叶绿)、矿、各种魂、四柱碎片、水晶碎块和困难模式怪物材料。
		// 出售策略、清仓(ChestPurge 用 Sellable)、存箱前先卖都不碰;要卖得用 /sell {"items":[...]} 点名
		public static bool IsCraftMaterial(Item it)
		{
			if (it == null || it.IsAir) return false;
			if (it.createTile == TileID.MetalBars) return true;
			if (it.createTile >= 0 && it.createTile < TileID.Sets.Ore.Length && TileID.Sets.Ore[it.createTile]) return true;
			return CraftMaterials.Contains(it.type);
		}

		static readonly System.Collections.Generic.HashSet<int> CraftMaterials = new()
		{
			ItemID.SoulofLight, ItemID.SoulofNight, ItemID.SoulofFlight, ItemID.SoulofSight, ItemID.SoulofMight, ItemID.SoulofFright,
			ItemID.FragmentSolar, ItemID.FragmentVortex, ItemID.FragmentNebula, ItemID.FragmentStardust, ItemID.LunarBar,
			ItemID.CrystalShard, ItemID.PixieDust, ItemID.UnicornHorn, ItemID.CursedFlame, ItemID.Ichor, ItemID.DarkShard, ItemID.LightShard,
			ItemID.HallowedBar, ItemID.ChlorophyteBar, ItemID.ShroomiteBar, ItemID.SpectreBar, ItemID.Ectoplasm, ItemID.BeetleHusk,
			ItemID.TurtleShell, ItemID.SpiderFang, ItemID.FrostCore, ItemID.AncientBattleArmorMaterial,
			ItemID.HellstoneBar, ItemID.Hellstone, ItemID.Obsidian, ItemID.MeteoriteBar,
		};

		// 同类工具(镐、斧、锤、钓竿)里比身上(背包 + 手上)最好那件差的。最好那件不卖,同样好的留一件
		static string Obsolete(Player p, Item it)
		{
			if (it.pick > 0 && it.pick < Best(p, x => x.pick)) return "淘汰的镐";
			if (it.axe > 0 && it.axe < Best(p, x => x.axe)) return "淘汰的斧";
			if (it.hammer > 0 && it.pick <= 0 && it.axe <= 0 && it.hammer < Best(p, x => x.hammer)) return "淘汰的锤";
			if (it.fishingPole > 0 && it.fishingPole < Best(p, x => x.fishingPole)) return "淘汰的钓竿";
			return null;
		}

		static int Best(Player p, System.Func<Item, int> power)
		{
			int best = 0;
			for (int i = 0; i < 58; i++) { var x = p.inventory[i]; if (x != null && !x.IsAir) best = System.Math.Max(best, power(x)); }
			return best;
		}

		// 护甲:同一部位比身上穿着的防御低的(穿着的在 armor[0..2])。时装栏(armor[10..12])不算。
		// 【11-19 联机第五天 克 bug 9】史莱姆皇后宝藏袋刚开出来的水晶刺客上衣+裤子,存箱前先卖时被当"淘汰的护甲"卖了(鱼那边的水晶刺客兜帽也是)。
		// 查下来:以前只比"同部位防御比身上那件低"—— 克穿着困难模式套,水晶刺客单件防御低就判淘汰,没管它是新一档的、有自己的套装效果、
		// 才刚开出来还没来得及试。现在这几种都不算淘汰:
		//   · 防御不比身上那件低(原来就有);
		//   · 刚拿到(捡起来/宝藏袋开出来/队友给的,RecentObtainTicks 内,见 NoteObtained);
		//   · 稀有度比身上那件高(新一档的装备,只是防御分配不同);
		//   · 身上(背包+穿着)凑得齐一整套(头身腿同一套,按内部名去掉部位后缀认),而且这套最高稀有度不低于身上穿的 —— 一整套新套装
		static bool ObsoleteArmor(Player p, Item it)
		{
			if (it.vanity || it.defense <= 0 && !(it.headSlot >= 0 || it.bodySlot >= 0 || it.legSlot >= 0)) return false;
			// 渔夫套加渔力,钓渔夫任务鱼用得上,防御低也不算淘汰(11-15 清仓实测被卖了才加)
			if (it.type is ItemID.AnglerHat or ItemID.AnglerVest or ItemID.AnglerPants) return false;
			int part = it.headSlot >= 0 ? 0 : it.bodySlot >= 0 ? 1 : it.legSlot >= 0 ? 2 : -1;
			if (part < 0) return false;
			var worn = p.armor[part];
			if (worn == null || worn.IsAir) return false;
			if (it.defense >= worn.defense) return false;
			if (RecentlyObtained(it.type)) return false;
			if (RecentlyUnequipped(it.type)) return false;
			if (it.rare > worn.rare) return false;
			if (FullNewSet(p, it)) return false;
			// 12-07 K1:身上(背包+穿着)凑得齐整套的,不管稀有度都当备用套装留着(以前要这套稀有度不低于穿着的,神圣套就被卖了)
			if (FullSet(p, it)) return false;
			// 12-07 K1:同部位得有比它好的备用(背包 0~57 别的格、附近已知箱子里的)才卖,而且它要比所有备用都差 —— 最好的那件备用永远留着
			if (!WorseThanAllSpares(p, it, part)) return false;
			return true;
		}

		// 同部位的备用(不算它自己、不算穿着的、不算时装):至少有一件,而且每件防御都比它高
		static bool WorseThanAllSpares(Player p, Item it, int part)
		{
			int spares = 0;
			bool worse = true;
			void Look(Item x)
			{
				if (x == null || x.IsAir || ReferenceEquals(x, it) || x.vanity) return;
				int xp = x.headSlot >= 0 ? 0 : x.bodySlot >= 0 ? 1 : x.legSlot >= 0 ? 2 : -1;
				if (xp != part) return;
				spares++;
				if (x.defense <= it.defense) worse = false;
			}
			for (int i = 0; i < 58 && i < p.inventory.Length; i++) Look(p.inventory[i]);
			// 附近(150 格内)客户端已知内容的箱子:联机没打开过的箱子里是空的,看不到就当没有(只会更保守)
			int px = (int)(p.Center.X / 16f), py = (int)(p.Center.Y / 16f);
			for (int c = 0; c < Main.maxChests; c++)
			{
				var ch = Main.chest[c];
				if (ch == null || ch.item == null || System.Math.Abs(ch.x - px) > 150 || System.Math.Abs(ch.y - py) > 150) continue;
				foreach (var x in ch.item) Look(x);
			}
			return spares > 0 && worse;
		}

		// 背包 + 穿着的凑得齐 it 那一套(头身腿),不看稀有度
		static bool FullSet(Player p, Item it)
		{
			string key = SetKey(it);
			if (key.Length == 0) return false;
			bool head = false, body = false, legs = false;
			void Look(Item x)
			{
				if (x == null || x.IsAir || x.vanity || SetKey(x) != key) return;
				if (x.headSlot >= 0) head = true;
				if (x.bodySlot >= 0) body = true;
				if (x.legSlot >= 0) legs = true;
			}
			for (int i = 0; i < 58 && i < p.inventory.Length; i++) Look(p.inventory[i]);
			for (int i = 0; i < 3; i++) Look(p.armor[i]);
			return head && body && legs;
		}

		// ───── 刚拿到的护甲 ─────
		// 背包里新出现的护甲(从地上捡起来的:宝藏袋/宝匣原版是掉在人身上再吸进包、队友扔在脚边的、怪掉的)记下时间,
		// RecentObtainTicks 内出售策略不当它淘汰。从箱子里取出来的不算(清仓 ChestPurge 就是取出来卖的)
		public const uint RecentObtainTicks = 60 * 60 * 20;
		static readonly System.Collections.Generic.Dictionary<int, uint> _obtained = new();

		public static void NoteObtained(Item it)
		{
			if (it == null || it.IsAir || it.vanity || !(it.headSlot >= 0 || it.bodySlot >= 0 || it.legSlot >= 0)) return;
			_obtained[it.type] = Main.GameUpdateCount;
		}

		public static bool RecentlyObtained(int type) =>
			_obtained.TryGetValue(type, out uint t) && Main.GameUpdateCount - t < RecentObtainTicks;

		public static void ClearObtained() { _obtained.Clear(); _unequipped.Clear(); }

		// ───── 刚换下来的护甲 ─────
		// 【12-02 修 12-01 克 K15】/home_stash 先卖淘汰品,把刚换下来、准备送鱼的铂金链甲卖了(穿上钻石长袍后它成了"淘汰的护甲")。
		// "刚拿到"只记捡起来的,自己脱下来的不算。现在盯着本机人物 armor[0..2]:哪件被换下来(那一格换成别的或空了)就记下种类,
		// RecentUnequipTicks(30 分钟)内出售策略不当它淘汰(存箱照存,只是不卖)
		public const uint RecentUnequipTicks = 60 * 60 * 30;
		static readonly System.Collections.Generic.Dictionary<int, uint> _unequipped = new();
		static readonly int[] _worn = new int[3];

		public static bool RecentlyUnequipped(int type) =>
			_unequipped.TryGetValue(type, out uint t) && Main.GameUpdateCount - t < RecentUnequipTicks;

		// SellPolicySystem 每 10 帧调:armor[0..2] 的种类变了,旧的那件记成"刚换下来"
		internal static void WatchArmor(Player p)
		{
			for (int i = 0; i < 3; i++)
			{
				var a = p.armor[i];
				int now = a == null || a.IsAir ? 0 : a.type;
				int was = _worn[i];
				if (now == was) continue;
				_worn[i] = now;
				if (was > 0)
				{
					_unequipped[was] = Main.GameUpdateCount;
					DiagLog.Write($"[sell] 换下 {Lang.GetItemNameValue(was)}{(now > 0 ? "、穿上 " + Lang.GetItemNameValue(now) : "")}:{RecentUnequipTicks / 3600} 分钟内出售策略不卖它");
				}
			}
		}

		// 刚进世界:当前穿着的当"原来就穿着",不算换下
		internal static void ResetWorn(Player p)
		{
			for (int i = 0; i < 3; i++) _worn[i] = p?.armor[i] is { IsAir: false } a ? a.type : 0;
		}

		// ───── 一整套 ─────
		// 同一套的认法:内部名去掉部位后缀(CrystalNinjaHelmet/Chestplate/Leggings → CrystalNinja,HallowedMask/PlateMail/Greaves → Hallowed)
		static readonly string[] PartSuffix =
		{
			"GreatHelm", "Headgear", "Helmet", "Helm", "Mask", "Hood", "Hat", "Cap", "Wig", "Brows", "Goggles",
			"Breastplate", "Chestplate", "PlateMail", "Plating", "ScaleMail", "Scalemail", "Chainmail", "Shirt", "Robe", "Jerkin", "Suit", "Shell", "Mail", "Body",
			"Leggings", "Greaves", "Pants", "Trousers", "Cuisses", "Tights", "Boots", "Legs",
		};

		static string SetKey(Item it)
		{
			string inner = it.type < ItemID.Count ? (ItemID.Search.TryGetName(it.type, out string n) ? n : "") : it.ModItem?.Name ?? "";
			if (inner.Length == 0) return "";
			foreach (var s in PartSuffix)
				if (inner.Length > s.Length && inner.EndsWith(s, System.StringComparison.Ordinal))
					return (it.ModItem?.Mod?.Name ?? "") + ":" + inner.Substring(0, inner.Length - s.Length);
			return "";
		}

		// 背包 + 穿着的里头身腿凑得齐 it 那一套,而且这套最高稀有度不低于身上穿着那三件的最高稀有度
		static bool FullNewSet(Player p, Item it)
		{
			string key = SetKey(it);
			if (key.Length == 0) return false;
			bool head = false, body = false, legs = false;
			int setRare = int.MinValue, wornRare = int.MinValue;
			void Look(Item x)
			{
				if (x == null || x.IsAir || x.vanity || SetKey(x) != key) return;
				if (x.headSlot >= 0) head = true;
				if (x.bodySlot >= 0) body = true;
				if (x.legSlot >= 0) legs = true;
				setRare = System.Math.Max(setRare, x.rare);
			}
			for (int i = 0; i < 58 && i < p.inventory.Length; i++) Look(p.inventory[i]);
			for (int i = 0; i < 3; i++)
			{
				Look(p.armor[i]);
				if (p.armor[i] != null && !p.armor[i].IsAir) wornRare = System.Math.Max(wornRare, p.armor[i].rare);
			}
			return head && body && legs && setRare >= wornRare;
		}

		// 【回城物品一律不卖】(11-19 联机第五天 鱼 bug 10:批量卖东西点名"魔镜",从箱子取出来的那面和热键栏第 9 格正在用的那面一起卖了)。
		// 魔镜、冰雪魔镜、手机、贝壳电话、魔法海螺、恶魔海螺:出售策略不卖,/sell 点名也不卖(SellJob.Hard)
		public static bool IsTravel(Item it) =>
			it != null && !it.IsAir && it.type is ItemID.MagicMirror or ItemID.IceMirror or ItemID.CellPhone
				or ItemID.Shellphone or ItemID.ShellphoneSpawn or ItemID.ShellphoneOcean or ItemID.ShellphoneHell
				or ItemID.MagicConch or ItemID.DemonConch;
	}

	// 记下"刚拿到的护甲"(见 SellPolicy.NoteObtained):本机人物从地上捡起来的护甲。原版宝藏袋/宝匣开出来的东西是掉在人身上再吸进包,也走这里
	public class SellPolicyPickupTag : Terraria.ModLoader.GlobalItem
	{
		public override bool OnPickup(Item item, Player player)
		{
			if (player != null && player.whoAmI == Main.myPlayer && Main.netMode != NetmodeID.Server) SellPolicy.NoteObtained(item);
			return true;
		}
	}

	public class SellPolicySystem : Terraria.ModLoader.ModSystem
	{
		static bool _armed;
		public override void OnWorldUnload() { SellPolicy.ClearObtained(); _armed = false; }

		public override void PostUpdatePlayers()
		{
			if (Main.netMode == NetmodeID.Server || Main.GameUpdateCount % 10 != 0) return;
			var p = Main.LocalPlayer;
			if (p == null || !p.active) return;
			if (!_armed) { _armed = true; SellPolicy.ResetWorn(p); return; }
			SellPolicy.WatchArmor(p);
		}
	}
}
