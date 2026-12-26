using System.Collections.Generic;
using Terraria;
using Terraria.ID;

namespace AiTerra
{
	// 【钩爪栏自动装备与升级】钩爪栏(miscEquips[4])为空时自动装入背包里最好的普通拉力钩;
	// 背包出现严格更强的普通拉力钩时自动升级替换(如抓钩 → 宝石钩 → 双钩 → 宝箱怪钩 → 蝙蝠钩 → 月钩)。
	// 特殊机制钩(失谐935/静止652/反重力446/松鼠865)不自动装也不自动顶替;手动 /equip 换钩后不会立刻把刚换下的旧更强钩又顶回去
	public static class HookFill
	{
		static uint _next;
		static readonly HashSet<int> _manualSkipped = new();

		static bool IsSpecialHook(int projType) => projType is 935 or 652 or 446 or 865;

		static bool IsHook(Item it) =>
			it != null && !it.IsAir && it.shoot > 0 && it.shoot < Main.projHook.Length && Main.projHook[it.shoot];

		// 复用 GameMovement.HookRangeOf 与 NavSnapshot.HookOf 的拉速表:综合射程 + 拉人速度 + 钩头速度 + 多钩加成
		internal static float Score(Item it)
		{
			if (!IsHook(it) || IsSpecialHook(it.shoot)) return -1f;
			float range = JevariaCombat.GameMovement.HookRangeOf(it.shoot);
			if (range <= 0f || range > 1000f) return -1f;   // 读不到真实射程的模组钩不参与自动替换
			int t = it.shoot;
			float pull = t == 315 ? 14f : t == 487 ? 12f : t is >= 646 and <= 649 ? 16f : 11f;
			float shoot = it.shootSpeed > 0f ? it.shootSpeed : 12f;
			bool multi = t >= ProjectileID.Sets.SingleGrappleHook.Length || !ProjectileID.Sets.SingleGrappleHook[t];
			return range + pull * 15f + shoot * 4f + (multi ? 20f : 0f);
		}

		// 玩家/Agent 手动 /equip 换了钩爪:记下此刻背包里已有的更强普通钩种类,避免自动逻辑把手动选择顶回去
		public static void NoteManualEquip(Player p)
		{
			_manualSkipped.Clear();
			if (p?.inventory == null) return;
			float cur = p.miscEquips is { Length: > 4 } ? Score(p.miscEquips[4]) : -1f;
			int limit = System.Math.Min(50, p.inventory.Length);
			for (int i = 0; i < limit; i++)
			{
				var it = p.inventory[i];
				if (IsHook(it) && Score(it) > cur) _manualSkipped.Add(it.type);
			}
		}

		static int FreeBagSlot(Player p)
		{
			for (int i = 10; i < 50 && i < p.inventory.Length; i++)
				if (p.inventory[i] == null || p.inventory[i].IsAir) return i;
			for (int i = 0; i < 10 && i < p.inventory.Length; i++)
				if (p.inventory[i] == null || p.inventory[i].IsAir) return i;
			return -1;
		}

		public static void Tick()
		{
			if (Main.gameMenu) { _manualSkipped.Clear(); _next = 0; return; }
			if (Main.GameUpdateCount < _next) return;
			_next = Main.GameUpdateCount + 60;
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead || p.whoAmI != Main.myPlayer || !AgentNetwork.CanAutomate) return;
			if (p.miscEquips == null || p.miscEquips.Length <= 4) return;
			if (p.grapCount > 0 || p.chest != -1 || p.talkNPC >= 0 || p.itemAnimation > 0) return;
			if (Main.mouseItem != null && !Main.mouseItem.IsAir) return;

			var cur = p.miscEquips[4];
			bool empty = cur == null || cur.IsAir;
			if (!empty)
			{
				// 特殊机制钩或未知射程模组钩:不自动顶替
				if (!IsHook(cur) || IsSpecialHook(cur.shoot)) return;
				if (Score(cur) < 0f) return;
			}
			float curScore = empty ? -1f : Score(cur);

			int best = -1;
			float bestScore = curScore + 0.5f;
			int limit = System.Math.Min(50, p.inventory.Length);
			for (int i = 0; i < limit; i++)
			{
				var it = p.inventory[i];
				if (it == null || it.IsAir || it.favorited || !IsHook(it)) continue;
				if (!empty && it.type == cur.type) continue;
				if (_manualSkipped.Contains(it.type)) continue;
				float sc = Score(it);
				if (sc > bestScore) { bestScore = sc; best = i; }
			}
			if (best < 0) return;

			var cand = p.inventory[best];
			int returnSlot = best;
			Item equipped = cand;
			if (cand.stack > 1)
			{
				if (!empty)
				{
					returnSlot = FreeBagSlot(p);
					if (returnSlot < 0) return;   // 背包满且候选是一摞,暂不换以免丢旧钩
				}
				equipped = cand.Clone();
				equipped.stack = 1;
				cand.stack--;
			}
			equipped.favorited = false;
			string oldName = empty ? "" : cur.Name ?? "";
			p.miscEquips[4] = equipped;
			if (cand.stack <= 0 || ReferenceEquals(equipped, cand)) p.inventory[best] = empty ? new Item() : cur;
			else if (!empty) p.inventory[returnSlot] = cur;

			if (Main.netMode == NetmodeID.MultiplayerClient)
			{
				NetMessage.SendData(MessageID.SyncEquipment, number: p.whoAmI, number2: best);
				if (returnSlot != best && returnSlot >= 0) NetMessage.SendData(MessageID.SyncEquipment, number: p.whoAmI, number2: returnSlot);
				NetMessage.SendData(MessageID.SyncEquipment, number: p.whoAmI, number2: PlayerItemSlotID.Misc0 + 4);
			}
			Recipe.FindRecipes();
			string why = empty ? "钩爪栏为空" : $"升级替换 {oldName}";
			DiagLog.Write($"[hookfill] {equipped.Name} 从背包 {best} 号装进钩爪栏({why})");
			EventBus.Emit("hook_equipped", "{\"name\":\"" + HttpServerSystem.JsonEscPublic(equipped.Name)
				+ "\",\"replaced\":\"" + HttpServerSystem.JsonEscPublic(oldName)
				+ "\",\"why\":\"" + HttpServerSystem.JsonEscPublic(why) + "\"}");
		}
	}
}
