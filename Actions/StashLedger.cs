using System.Collections.Generic;
using System.Linq;
using System.Text;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace AiTerra
{
	// 存过东西的箱子跟着世界存,换一个世界就是另一份
	public class StashLedgerSave : ModSystem
	{
		public override void SaveWorldData(TagCompound tag) => StashLedger.Save(tag);
		public override void LoadWorldData(TagCompound tag) => StashLedger.Load(tag);
		public override void ClearWorld() => StashLedger.Load(new TagCompound());
	}

	// 【存过的箱子】。/stash_list 只看身边 80 格,人一走远就不知道东西放哪个箱子了。
	// 存箱、取箱、/container_put 经手过的箱子记下坐标,查的时候不限距离。
	// 只记坐标不记内容:单机 Main.chest 就是箱子现在的样子,记一份反而会过期。
	// 联机客户端没打开过的箱子读出来是空的,结果里标 live=false
	public static class StashLedger
	{
		const int ChestSlots = 40;

		// 只换不改:HTTP 走 OnMain,存档在主线程
		static List<(int x, int y)> _chests = new();

		public static void Note(Chest ch)
		{
			if (ch == null) return;
			bool added = AddLocal(ch.x, ch.y);
			if (added) DiagLog.Write($"[stash] 记下箱子 ({ch.x},{ch.y}),共 {_chests.Count} 个");
			if (Main.netMode == NetmodeID.MultiplayerClient) ChestFinder.NoteStash(ch.x, ch.y);
		}

		public static void NoteServer(int x, int y)
		{
			if (AddLocal(x, y)) DiagLog.Write($"[stash] 服务端记下箱子 ({x},{y}),共 {_chests.Count} 个");
		}

		static bool AddLocal(int x, int y)
		{
			if (_chests.Contains((x, y))) return false;
			_chests = new List<(int, int)>(_chests) { (x, y) };
			return true;
		}

		// 这个箱子(左上角)存过东西:家里的储物箱,开宝箱后挖空箱子时不挖
		public static bool Knows(int x, int y) => _chests.Contains((x, y));

		public static void Save(TagCompound tag) =>
			tag["stash_chests"] = _chests.SelectMany(c => new[] { c.x, c.y }).ToArray();

		public static void Load(TagCompound tag)
		{
			var v = tag.ContainsKey("stash_chests") ? tag.GetIntArray("stash_chests") : System.Array.Empty<int>();
			var all = new List<(int, int)>();
			for (int i = 0; i + 1 < v.Length; i += 2) all.Add((v[i], v[i + 1]));
			_chests = all;
		}

		// 还在的箱子,近的在前。拆掉的顺手从账上划掉
		static List<(int x, int y, int idx, int dist)> Live(Player p)
		{
			int cx = (int)(p.Center.X / 16f), cy = (int)(p.Center.Y / 16f);
			var live = new List<(int x, int y, int idx, int dist)>();
			var kept = new List<(int, int)>();
			foreach (var (x, y) in _chests)
			{
				int idx = Chest.FindChest(x, y);
				if (idx < 0 || Main.chest[idx]?.item == null) { DiagLog.Write($"[stash] 箱子 ({x},{y}) 不在了,从账上划掉"); continue; }
				kept.Add((x, y));
				live.Add((x, y, idx, System.Math.Max(System.Math.Abs(x - cx), System.Math.Abs(y - cy))));
			}
			if (kept.Count != _chests.Count) _chests = kept;
			return live.OrderBy(c => c.dist).ToList();
		}

		// 账上的箱子里一共有几个这种东西(装备建议 /gear_advice 判"家里有没有"),同时累加魔法存储核心库存
		public static int CountInChests(Player p, int type)
		{
			int n = 0;
			foreach (var c in Live(p))
				foreach (var it in Main.chest[c.idx].item.Take(ChestSlots))
					if (it != null && !it.IsAir && it.type == type) n += it.stack;
			n += MagicStorageOps.CountStored(type);
			return n;
		}

		// 某样东西在哪个账上的箱子里,离人最近的那个。给 /stash_take 报"附近没有,但远处有"
		public static (int x, int y, int dist)? Find(Player p, string want)
		{
			foreach (var c in Live(p))
				if (Main.chest[c.idx].item.Take(ChestSlots).Any(it => it != null && !it.IsAir && Stash.Matches(it, want)))
					return (c.x, c.y, c.dist);
			if (MagicStorageCompat.Loaded && MagicStorageOps.CurrentSnapshot() is { } snap)
			{
				foreach (var h in snap.Hearts)
					if (h.Items.Any(e => Stash.MatchesType(e.Type, want)))
					{
						var (ax, ay, d) = MagicStorageOps.NearestAccess(p, h);
						return (ax, ay, d);
					}
			}
			return null;
		}

		// 查询用的储物箱集合:账本已记录的 ∪ 家里/NPC房子/晶塔/床附近的储物箱(去重,排除上锁和陷阱箱)。
		// 只用于查询与定位,不改动 _chests 本身(避免影响开箱后不挖箱子的保护语义或污染存档)
		static List<(int x, int y, int idx, int dist)> LiveForQuery(Player p)
		{
			var live = Live(p);
			var seen = new HashSet<(int x, int y)>(live.Select(c => (c.x, c.y)));
			var anchors = ChestFinder.HomeAnchorsPublic();
			int cx = (int)(p.Center.X / 16f), cy = (int)(p.Center.Y / 16f);
			for (int i = 0; i < Main.chest.Length; i++)
			{
				var ch = Main.chest[i];
				if (ch?.item == null || seen.Contains((ch.x, ch.y)) || !Predicates.InBounds(ch.x, ch.y)) continue;
				if (!ChestFinder.AtHomePublic(anchors, ch.x, ch.y)) continue;
				var tile = Main.tile[ch.x, ch.y];
				if (!tile.HasTile || !Main.tileContainer[tile.TileType]) continue;
				if (Chest.IsLocked(ch.x, ch.y) || HttpServerSystem.IsFakeChestPublic(ch.x, ch.y)) continue;
				seen.Add((ch.x, ch.y));
				live.Add((ch.x, ch.y, i, System.Math.Max(System.Math.Abs(ch.x - cx), System.Math.Abs(ch.y - cy))));
			}
			return live.OrderBy(c => c.dist).ToList();
		}

		// 账上 + 家附近箱子里满足 match 的物品总数、数量最多的那一种、以及最近的箱子位置
		public static int CountWhere(Player p, System.Func<Item, bool> match, out string topName, out (int x, int y, int dist)? nearest)
		{
			topName = "";
			nearest = null;
			if (p == null || match == null) return 0;
			int total = 0;
			var byType = new Dictionary<int, int>();
			foreach (var c in LiveForQuery(p))
			{
				bool hit = false;
				foreach (var it in Main.chest[c.idx].item.Take(ChestSlots))
				{
					if (it == null || it.IsAir || !match(it)) continue;
					total += it.stack;
					byType[it.type] = byType.GetValueOrDefault(it.type) + it.stack;
					hit = true;
				}
				if (hit && nearest == null) nearest = (c.x, c.y, c.dist);
			}
			if (byType.Count > 0)
			{
				var top = byType.OrderByDescending(kv => kv.Value).First();
				topName = $"{Lang.GetItemNameValue(top.Key)}×{top.Value}";
			}
			return total;
		}

		// 给服务端回包用:返回账本 + 家里储物箱的权威坐标、距离、空格与物品 [type,stack,...]
		public static (int recorded, List<(int x, int y, int dist, int free, int[] it)> chests) Snapshot(Player p)
		{
			var list = new List<(int x, int y, int dist, int free, int[] it)>();
			foreach (var c in LiveForQuery(p))
			{
				int free = 0;
				var itList = new List<int>();
				foreach (var it in Main.chest[c.idx].item.Take(ChestSlots))
				{
					if (it == null || it.IsAir) { free++; continue; }
					itList.Add(it.type);
					itList.Add(it.stack);
				}
				list.Add((c.x, c.y, c.dist, free, itList.ToArray()));
			}
			return (list.Count, list);
		}

		// name 为空列全部;给了只列装着它的箱子,每个箱子只报对得上的那几样
		public static string Json(Player p, string name)
		{
			bool filter = !string.IsNullOrWhiteSpace(name);
			bool live = Main.netMode != NetmodeID.MultiplayerClient;
			var total = new Dictionary<string, int>();
			var parts = new List<string>();
			var chests = LiveForQuery(p);
			foreach (var c in chests)
			{
				var items = new Dictionary<string, int>();
				int free = 0;
				foreach (var it in Main.chest[c.idx].item.Take(ChestSlots))
				{
					if (it == null || it.IsAir) { free++; continue; }
					if (filter && !Stash.Matches(it, name.Trim())) continue;
					items[it.Name] = items.GetValueOrDefault(it.Name) + it.stack;
					total[it.Name] = total.GetValueOrDefault(it.Name) + it.stack;
				}
				if (filter && items.Count == 0) continue;
				parts.Add($"{{\"x\":{c.x},\"y\":{c.y},\"dist\":{c.dist},\"free\":{free},\"items\":{Obj(items)}}}");
			}
			string msJson = MagicStorageOps.StashListArrayJson(p, MagicStorageOps.CurrentSnapshot(), name, null, total);
			return new StringBuilder("{\"ok\":true,\"live\":").Append(live ? "true" : "false")
				// 11-26 P1-7:联机客户端读到的是本机上次打开这个箱子时的样子,队友拿走了这里看不出来(鱼 stash_list 报 58 个神圣锭,chest_take 一开是空的)
				.Append(live ? "" : ",\"note\":\"联机:服务器查询未响应,内容是本机上次打开各箱子时看到的,未打开过的会显示为空,请勿当作空箱子;要准的就 /stash_take 去开一下\"")
				.Append(",\"recorded\":").Append(chests.Count)
				.Append(",\"count\":").Append(parts.Count)
				.Append(",\"total\":").Append(Obj(total))
				.Append(",\"chests\":[").Append(string.Join(",", parts)).Append("]")
				.Append(msJson != "[]" ? ",\"magic_storage\":" + msJson : "")
				.Append("}").ToString();
		}

		static string Obj(Dictionary<string, int> d) =>
			"{" + string.Join(",", d.Select(kv => "\"" + HttpServerSystem.JsonEscPublic(kv.Key) + "\":" + kv.Value)) + "}";
	}
}
