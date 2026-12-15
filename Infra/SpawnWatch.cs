using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【床边重生点看门狗】(11-24 联机第九天 克文第 15 条:/set_spawn 在战斗平台1 (3612,219)、战斗平台2 (1048,392) 的床都回 ok,
	// 之后死了却复活在家 (3199,318))。查日志:23:52 那次确实复活在平台1 的床 (3609,217);换到平台2 的床以后每次都回家。
	// 测试档里看:平台2(和平台1)的床已经不在了 —— 床是设完重生点以后被打掉/拆掉的。复活时 Player.Spawn → FindSpawn → CheckSpawn
	// (床还在、床头 3x3 没实心块、StartRoomCheck 房间检查;装了「更好的体验」实测会放宽)不过就悄悄回世界出生点。
	// 这里每 5 秒看一次存下的重生点,一失效就发 spawn_invalid 事件 + 记日志,别等下次死了才发现。/spawn_status 随时查
	public class SpawnWatch : ModPlayer
	{
		static bool _warned;
		public static string Last = "";

		public override void OnEnterWorld() { _warned = false; Last = ""; _prevX = int.MinValue; LastChange = ""; }

		// ───── 【重生点只许自己点名改】(12-06 鱼 #2 / 克 K11 / 12-07 #7) ─────
		// 12-06:鱼 23:13 /set_spawn 设回家里的床 (3232,416),石巨人打着打着变成了神庙门口克放的床 (5684,1447),日志里没有任何 [spawn] 记录;
		// 当时鱼正传到克身边 (5692,1445)、贴着那张床举盾格挡石巨人之拳。12-07 克的重生点也悄悄变成了地牢里的床 (1009,1429),
		// 克刚从那张床上走过、在地牢里举盾挡圣骑士锤。原版右键(controlUseTile)时光标落在够得着的床上,TileInteractionsUse 就会
		// ChangeSpawn(再点自己那张就 RemoveSpawn);举盾/格挡就是按住右键、光标瞄着怪 —— 怪正好在床上方,重生点就被改了。
		// (推测:没有逐帧日志能确认是哪一下;能确认的是改的时候没走任何设重生点的接口)
		// 现在每帧比一次 SpawnX/Y:
		//   · 接口(/set_spawn、/clear_spawn、/tile_use 点床、盖出生点房子)改的:先 Allow,照常记一笔、发 spawn_changed
		//   · 床坏了/被挡,游戏自己清成 -1 的:记一笔、发 spawn_changed(死了回世界出生点)
		//   · 别的(AI 窗口里自动按右键碰到了床):改回原来的,发 spawn_changed(reverted=true)说清楚;真人窗口不改回,只记+发事件
		// 每个玩家只改自己的(Player.SpawnX/Y 本来就是各存各的,这里只看 Main.myPlayer)
		static int _prevX = int.MinValue, _prevY;
		static uint _allowUntil;
		static string _allowWho = "";
		public static string LastChange = "";

		// 接下来 frames 帧内的重生点变化是 who 点名改的,不拦
		public static void Allow(string who, int frames = 30)
		{
			_allowUntil = Main.GameUpdateCount + (uint)frames;
			_allowWho = who;
		}

		static string Pt(int x, int y) => x >= 0 && y >= 0 ? $"床 ({x},{y})" : $"没设床(世界出生点 ({Main.spawnTileX},{Main.spawnTileY}))";

		static void WatchChange(Player p)
		{
			if (_prevX == int.MinValue) { _prevX = p.SpawnX; _prevY = p.SpawnY; return; }
			if (p.SpawnX == _prevX && p.SpawnY == _prevY) return;
			int ox = _prevX, oy = _prevY, nx = p.SpawnX, ny = p.SpawnY;
			string by, detail;
			bool reverted = false;
			if (Main.GameUpdateCount <= _allowUntil)
			{
				by = _allowWho;
				detail = $"重生点 {Pt(ox, oy)} → {Pt(nx, ny)}({by})";
			}
			else if (nx < 0 && ox >= 0 && Why(ox, oy).Length > 0)
			{
				by = "game";
				detail = $"原来的床 ({ox},{oy}) 失效了({Why(ox, oy)}),游戏把重生点清掉了,死了回世界出生点 ({Main.spawnTileX},{Main.spawnTileY})";
			}
			else if (AgentNetwork.CanAutomate)
			{
				by = "auto_right_click";
				reverted = true;
				if (ox >= 0) p.ChangeSpawn(ox, oy); else p.RemoveSpawn();
				detail = $"重生点被没点名的操作改成了 {Pt(nx, ny)}(多半是举盾/格挡/右键时光标落在了那张床上,原版右键床就会设重生点),已改回 {Pt(p.SpawnX, p.SpawnY)}。要换床用 /set_spawn";
			}
			else
			{
				by = "manual";
				detail = $"重生点 {Pt(ox, oy)} → {Pt(nx, ny)}(真人窗口自己改的,不拦)";
			}
			_prevX = p.SpawnX; _prevY = p.SpawnY;
			bool near = NurseRetreat.SpawnNearNurse(p, out int nd, out string nt);
			LastChange = detail;
			DiagLog.Write($"[spawn] {detail};{nt}");
			EventBus.Emit("spawn_changed", "{\"from\":[" + ox + "," + oy + "],\"to\":[" + p.SpawnX + "," + p.SpawnY + "],\"by\":\"" + by + "\",\"reverted\":" + (reverted ? "true" : "false")
				+ ",\"nurse_ok\":" + (near ? "true" : "false") + ",\"nurse_dist\":" + nd
				+ ",\"detail\":\"" + HttpServerSystem.JsonEscPublic(detail + ";" + nt + (near ? "" : $"。打 boss 时护士撤退会失效(重生点要在护士 {NurseRetreat.NurseFarCells} 格内)")) + "\"}");
		}

		public override void PostUpdate()
		{
			if (Player.whoAmI != Main.myPlayer || Main.netMode == NetmodeID.Server) return;
			if (!Main.gameMenu && Player.active) WatchChange(Player);
			if (Main.GameUpdateCount % 300 != 0) return;
			var p = Player;
			if (p.SpawnX < 0 || p.SpawnY < 0) { _warned = false; return; }
			string why = Why(p.SpawnX, p.SpawnY);
			if (why.Length == 0) { if (_warned) DiagLog.Write($"[spawn] 床边重生点 ({p.SpawnX},{p.SpawnY}) 又合法了"); _warned = false; Last = ""; return; }
			if (_warned) return;
			_warned = true;
			Last = $"床边重生点 ({p.SpawnX},{p.SpawnY}) 失效了:{why}。现在死了会回世界出生点 ({Main.spawnTileX},{Main.spawnTileY});修好床再 /set_spawn";
			DiagLog.Write("[spawn] " + Last);
			EventBus.Emit("spawn_invalid", "{\"spawn\":[" + p.SpawnX + "," + p.SpawnY + "],\"detail\":\"" + HttpServerSystem.JsonEscPublic(Last) + "\"}");
		}

		// "" = 合法;不然说 CheckSpawn 卡在哪(同样的格:(x, y-1) 是床,x-1..x+1、y-3..y-1 不能有实心块)
		public static string Why(int x, int y)
		{
			if (Player.CheckSpawn(x, y)) return "";
			if (x < 10 || y < 10 || x >= Main.maxTilesX - 10 || y >= Main.maxTilesY - 10) return "坐标出界";
			var bed = Main.tile[x, y - 1];
			if (!bed.HasTile || !TileID.Sets.IsValidSpawnPoint[bed.TileType]) return $"({x},{y - 1}) 那格的床没了(现在是 {(bed.HasTile ? "tile " + bed.TileType : "空")})";
			var blocks = new System.Collections.Generic.List<string>();
			for (int i = x - 1; i <= x + 1; i++)
				for (int j = y - 3; j < y; j++)
				{
					var t = Main.tile[i, j];
					if (t.HasUnactuatedTile && (Main.tileSolid[t.TileType] || t.TileType == TileID.Bubble) && !Main.tileSolidTop[t.TileType]) blocks.Add($"({i},{j})tile{t.TileType}");
				}
			return blocks.Count > 0 ? "床上方被实心块挡住:" + string.Join(" ", blocks) : "游戏的 CheckSpawn 不认(多半是床所在的房间不合法:要封闭、大小合适)";
		}
	}
}
