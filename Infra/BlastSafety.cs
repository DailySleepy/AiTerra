using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.Chat;
using Terraria.ID;

namespace AiTerra
{
	// 【施工别炸到队友 / 真人主播】(12-06 克 K16:建大战斗平台2 时主播 Nek 站在场地里 (3149,454) 被炸死,之后又死两次)。
	// 查 Nek 窗口日志:那一下是「弹幕爆炸兔」835 伤害 —— FTW 世界的兔子是爆炸兔(NPC 614),被打死就生成爆炸弹幕(281),
	// FTW 下这个爆炸打所有玩家(Projectile.cs:getGoodWorld && type==281)。鱼在右半清地形,挥镐把旁边的爆炸兔打死了,炸到站在边上的主播。
	// 模组里会主动放炸药的是寻路的炸弹开路(NavBlast),建场地本身不放炸药。这里放两边共用的小工具:
	//   · 找某点 cells 格内的别的玩家(不含自己;真人 = 最近 60 秒没报过 TeamStatus 的,多半是主播窗口);
	//   · 在游戏聊天里提醒(联机走原版聊天,所有人可见;同一件事按 key 限频),同时推 blast_safety 事件给 agent。
	public static class BlastSafety
	{
		public static bool IsHuman(Player o) => o != null && !TeamStatus.IsAi(o.whoAmI);

		public static List<Player> OthersNear(Vector2 worldPos, float cells)
		{
			var list = new List<Player>();
			float r = cells * 16f;
			for (int i = 0; i < Main.maxPlayers; i++)
			{
				var o = Main.player[i];
				if (o == null || !o.active || o.dead || i == Main.myPlayer) continue;
				if (Vector2.Distance(o.Center, worldPos) <= r) list.Add(o);
			}
			return list;
		}

		// 别的玩家站在这个矩形(格)里,外扩 margin 格
		public static List<Player> OthersInRect(int left, int top, int right, int bottom, int margin)
		{
			var list = new List<Player>();
			for (int i = 0; i < Main.maxPlayers; i++)
			{
				var o = Main.player[i];
				if (o == null || !o.active || o.dead || i == Main.myPlayer) continue;
				int x = (int)(o.Center.X / 16f), y = (int)(o.Center.Y / 16f);
				if (x >= left - margin && x <= right + margin && y >= top - margin && y <= bottom + margin) list.Add(o);
			}
			return list;
		}

		public static string Names(IEnumerable<Player> ps) =>
			string.Join("、", ps.Select(o => o.name + (IsHuman(o) ? "(真人)" : "")));

		public static string Mentions(IEnumerable<Player> ps) =>
			string.Join(" ", ps.Select(o => "@" + o.name));

		// 离 p 最近、cells 格内的爆炸兔;非 FTW 或身上有「小动物友谊指南」(打不到小动物)时不算
		public static NPC ExplosiveBunnyNear(Player p, float cells)
		{
			if (!Main.getGoodWorld || p == null || p.dontHurtCritters) return null;
			NPC best = null;
			float bd = cells * 16f;
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (n == null || !n.active || n.type != NPCID.ExplosiveBunny || n.SpawnedFromStatue) continue;   // 雕像刷的爆炸 0 伤害
				float d = Vector2.Distance(n.Center, p.Center);
				if (d <= bd) { bd = d; best = n; }
			}
			return best;
		}

		static readonly Dictionary<string, long> _last = new();

		// 游戏聊天提醒(联机所有人看得到),同一个 key cooldownMs 内只说一次;返回 true = 这次真说了
		public static bool Warn(string key, string text, int cooldownMs = 60000)
		{
			long now = EventBus.NowMs();
			if (_last.TryGetValue(key, out long t) && now - t < cooldownMs) return false;
			_last[key] = now;
			if (text.Length > 190) text = text.Substring(0, 190);
			try
			{
				if (Main.netMode == NetmodeID.MultiplayerClient) { ChatLog.MarkAgent(text); ChatHelper.SendChatMessageFromClient(new ChatMessage(text)); }
				else Main.NewText(text, 255, 200, 80);
			}
			catch (System.Exception e) { DiagLog.Write("[blast-safety] 发聊天失败:" + e.Message); }
			DiagLog.Write($"[blast-safety] 提醒({key}):{text}");
			EventBus.Emit("blast_safety", "{\"key\":\"" + HttpServerSystem.JsonEscPublic(key) + "\",\"text\":\"" + HttpServerSystem.JsonEscPublic(text) + "\"}");
			return true;
		}
	}
}
