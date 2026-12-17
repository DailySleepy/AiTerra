using System.Linq;
using Terraria;

namespace AiTerra
{
	// 【身上钱多了就存进宠物】(11-06 主播:身上超过 10 金时打开宠物把钱放进去)。
	// 存钱罐里的钱照样能买东西、重铸(原版买东西会从存钱罐扣),死了也不会掉。
	// 只在手上没活的时候做:打架、挖、放东西、挥武器、开着箱子/商店/对话、回城、换世界、重铸、回家存放、别的宠物存取时都不动;
	// 宠物不在身边就不动。一次没存成(被打断、宠物满了)歇 30 秒再看
	public static class AutoCoinBank
	{
		public static bool Enabled = true;                 // Config.AutoBankCoins 写进来;/pet_bank {"op":"auto_coins"} 临时开关
		// 前期(没进困难模式)身上 3 金就存,困难模式 10 金(11-12 主播,专家死了掉钱多)。agent 用 {"gold":N} 设过就按它的
		static long? _customCopper;
		public static long ThresholdCopper
		{
			get => _customCopper ?? (Main.hardMode ? 10 * 10000 : 3 * 10000);
			set => _customCopper = value;
		}
		// 无便携宠物时,身上达到分阶段"大额"阈值发 coins_high 事件提醒回家存钱:
		// 开荒早期(克眼 & 邪恶 boss 均未击败):10 金;肉前中后期:30 金;困难模式后:80 金
		static long? _customLargeCopper;
		public static long LargeThresholdCopper
		{
			get => _customLargeCopper ?? (Main.hardMode ? 80 * 10000 : (NPC.downedBoss1 || NPC.downedBoss2) ? 30 * 10000 : 10 * 10000);
			set => _customLargeCopper = value;
		}
		static string StageLabel() => Main.hardMode ? "困难模式" : (NPC.downedBoss1 || NPC.downedBoss2) ? "肉前中后期" : "开荒早期";

		const int CheckEvery = 60, RetryTicks = 60 * 30, WarnCooldownTicks = 60 * 60 * 3;
		static int _check, _cool, _warnCool, _homeScanCool;
		static bool _mine;
		static string _homePiggyWorld = "";
		static int _homePiggyX = -1, _homePiggyY = -1;
		public static bool HasHomePiggy => _homePiggyX >= 0 && _homePiggyY >= 0 && _homePiggyWorld == (Main.worldName ?? "");
		public static string Last = "";

		public static long PocketCopper(Player p) => Utils.CoinsCount(out _, p.inventory.Take(58).ToArray());

		static string Busy(Player p)
		{
			if (PetBank.IsRunning) return "宠物存取中";
			if (HomeStash.IsRunning) return "回家存放中";
			if (ReforgeJob.IsRunning) return "重铸中";
			if (SellJob.IsRunning) return "卖东西中";
			if (Recall.IsRunning || WorldSwitch.IsRunning) return "回城/换世界中";
			if (Combat.HoldsHand) return "在打架";
			if (p.itemAnimation > 0 || ItemUseCoordinator.IsActive || MineCoordinator.IsActive || PlaceAction.IsRunning || PlaceAnywhere.IsRunning) return "手上在干活";
			if (p.talkNPC != -1 || p.chest != -1 || BotShop.IsOpen()) return "开着对话/箱子/商店";
			if (p.grapCount > 0 || p.mount.Active) return "钩爪/坐骑";
			return null;
		}

		static void RefreshHomePiggy(Player p)
		{
			string w = Main.worldName ?? "";
			if (_homePiggyWorld != w) { _homePiggyWorld = w; _homePiggyX = -1; _homePiggyY = -1; _homeScanCool = 0; }
			if (_homeScanCool > 0) { _homeScanCool -= CheckEvery; return; }
			_homeScanCool = 60 * 5;
			var home = HomeStash.HomeTile(p, out _);
			// 联机时家里区块没加载就不覆盖缓存(等回到家附近加载后再核对)
			if (Main.netMode == Terraria.ID.NetmodeID.MultiplayerClient
				&& !Main.sectionManager.SectionLoaded(Netplay.GetSectionX(home.x), Netplay.GetSectionY(home.y)))
				return;
			if (PetBank.FindPiggyBankAround(home.x, home.y, 80, 50, out int hx, out int hy))
			{
				_homePiggyX = hx; _homePiggyY = hy;
			}
			else
			{
				_homePiggyX = -1; _homePiggyY = -1;
			}
		}

		public static void Tick()
		{
			// 自己发起的那次存完了,记一下结果
			if (_mine && !PetBank.IsRunning)
			{
				_mine = false;
				Last = $"{PetBank.Outcome} {PetBank.Last} {PetBank.Reason}".Trim();
				if (PetBank.Outcome != "done") _cool = RetryTicks;
				DiagLog.Write($"[autocoin] 结束:{Last}");
			}
			if (!Enabled || ++_check < CheckEvery) return;
			_check = 0;
			if (_warnCool > 0) _warnCool = System.Math.Max(0, _warnCool - CheckEvery);
			if (_cool > 0) { _cool -= CheckEvery; return; }
			var p = Main.LocalPlayer;
			if (Main.gameMenu || p == null || !p.active || p.dead) return;
			RefreshHomePiggy(p);
			long pocket = PocketCopper(p);
			if (pocket < LargeThresholdCopper) _warnCool = 0;
			if (pocket <= ThresholdCopper) return;
			// 只存金币和铂金币(主播 11-10)。超过线的全是银币铜币时存不了什么,别开宠物空转
			if (!p.inventory.Take(58).Any(it => it != null && !it.IsAir && it.type is Terraria.ID.ItemID.GoldCoin or Terraria.ID.ItemID.PlatinumCoin)) return;
			if (Busy(p) != null) return;

			// 路径 1 & 2:身边已有存钱罐宠物,或背包有飞猪存钱罐(钱币槽 MoneyTrough)时自动召唤并存入
			if (PetBank.FindPet(p) != null || PetBank.HasMoneyTrough(p))
			{
				if (!PetBank.Start("deposit", "", 0, "", out string why, PetBank.Coins))
				{
					Last = "没存成:" + why;
					_cool = RetryTicks;
					DiagLog.Write($"[autocoin] 身上 {ReforgeJob.Money(pocket)},{Last}");
					return;
				}
				_mine = true;
				DiagLog.Write($"[autocoin] 身上 {ReforgeJob.Money(pocket)} 超过 {ReforgeJob.Money(ThresholdCopper)},打开宠物存钱");
				return;
			}

			// 路径 3A:人就在小猪存钱罐家具交互范围内,原地顺手存入
			if (PetBank.FindNearbyPiggyBank(p, out int tx, out int ty))
			{
				if (!PetBank.StartTile(tx, ty, out string why, PetBank.Coins))
				{
					Last = "没存成:" + why;
					_cool = RetryTicks;
					DiagLog.Write($"[autocoin] 身上 {ReforgeJob.Money(pocket)},小猪存钱罐{Last}");
					return;
				}
				_mine = true;
				DiagLog.Write($"[autocoin] 身上 {ReforgeJob.Money(pocket)} 超过 {ReforgeJob.Money(ThresholdCopper)},顺手存入身旁小猪存钱罐 ({tx},{ty})");
				return;
			}

			// 路径 3B:无便携宠物且不在存钱罐旁,达到分阶段大额阈值时发 coins_high 事件提醒 Agent 回家存钱
			if (pocket >= LargeThresholdCopper && _warnCool <= 0 && HomeStash.LiveBoss() == null && PetBank.CanFitCoins(p))
			{
				_warnCool = WarnCooldownTicks;
				string stage = StageLabel();
				string pocketStr = ReforgeJob.Money(pocket);
				string largeStr = ReforgeJob.Money(LargeThresholdCopper);
				bool hasHome = HasHomePiggy;
				string hint = hasHome
					? $"身上已有 {pocketStr}（达到{stage}大额线 {largeStr}），身边没有存钱罐宠物，建议适时用 tb_stash 回家存箱顺带把钱存进家里的小猪存钱罐"
					: $"身上已有 {pocketStr}（达到{stage}大额线 {largeStr}），身边没有存钱罐宠物且家里未发现小猪存钱罐，注意防死亡掉钱（可找商人买小猪存钱罐放家里）";
				Last = $"大额提醒:{pocketStr} >= {largeStr}({stage})";
				DiagLog.Write($"[autocoin] {hint}");
				EventBus.Emit("coins_high",
					"{\"pocket\":\"" + HttpServerSystem.JsonEscPublic(pocketStr)
					+ "\",\"threshold\":\"" + HttpServerSystem.JsonEscPublic(largeStr)
					+ "\",\"stage\":\"" + HttpServerSystem.JsonEscPublic(stage)
					+ "\",\"home_piggy\":" + (hasHome ? "true" : "false")
					+ ",\"hint\":\"" + HttpServerSystem.JsonEscPublic(hint) + "\"}");
			}
		}

		public static string StatusJson()
		{
			var p = Main.LocalPlayer;
			long pocket = p != null && p.active ? PocketCopper(p) : 0;
			return "{\"ok\":true,\"on\":" + (Enabled ? "true" : "false")
				+ ",\"threshold\":\"" + ReforgeJob.Money(ThresholdCopper) + "\",\"large_threshold\":\"" + ReforgeJob.Money(LargeThresholdCopper)
				+ "\",\"stage\":\"" + StageLabel() + "\",\"pocket\":\"" + ReforgeJob.Money(pocket) + "\""
				+ ",\"has_trough\":" + (PetBank.HasMoneyTrough(p) ? "true" : "false")
				+ ",\"home_piggy\":" + (HasHomePiggy ? "true" : "false")
				+ ",\"busy\":\"" + HttpServerSystem.JsonEscPublic(p != null && p.active ? Busy(p) ?? "" : "") + "\""
				+ ",\"last\":\"" + HttpServerSystem.JsonEscPublic(Last) + "\"}";
		}
	}
}
