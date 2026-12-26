using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Terraria;
using Terraria.ID;

namespace AiTerra
{
	// 【MagicStorage 制作单元工作台管理 (/ms_station) + 魔法存储同步合成协调 (/craft 扩展)】
	public static class MagicStationJob
	{
		const string Log = "[ms-station]";
		const int ReachMargin = 2;
		const int WaitTimeoutTicks = 60 * 6;

		enum Ph { Idle, Walk, Wait, Done }
		static Ph _ph = Ph.Idle;
		static bool _deposit; // true=放入工作台, false=取出工作台
		static int _caX, _caY, _itemType, _bagSlot = -1, _seq, _waitTicks;
		static string _itemName = "";
		static bool _remote;
		static int _navRetry;
		const int MaxNavRetry = 2;

		public static string Outcome = "idle";
		public static string Reason = "";
		public static bool IsRunning => _ph is Ph.Walk or Ph.Wait;

		public static bool Start(string op, string rawItem, int? wantX, int? wantY, MagicStorageCompat.WorldSnapshot snap, out string why)
		{
			why = "";
			if (!MagicStorageCompat.Loaded) { why = "no_magic_storage"; return false; }
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead) { why = "no_player"; return false; }
			if (IsRunning) { why = "busy"; return false; }

			op = (op ?? "").Trim().ToLowerInvariant();
			if (op != "deposit" && op != "withdraw") { why = "bad_op: 只支持 list / deposit / withdraw"; return false; }
			bool dep = op == "deposit";

			snap ??= MagicStorageOps.CurrentSnapshot();
			var found = MagicStorageOps.FindCraftingAccess(p, snap, wantX, wantY);
			if (found is not { } hit)
			{
				why = wantX != null
					? $"crafting_access_not_found: ({wantX},{wantY}) 没有可访问的魔法制作单元"
					: "no_crafting_access: 世界里没有找到可访问的魔法制作单元(TECraftingAccess)";
				return false;
			}

			int itemType = 0;
			int bagSlot = -1;
			if (dep)
			{
				// 在背包 0~57 找要放的工作台
				var pool = p.inventory.Take(58).Where(it => it != null && !it.IsAir).ToList();
				itemType = Stash.PickType(pool, rawItem ?? "", out string amb);
				if (itemType < 0) { why = amb; return false; }
				if (itemType == 0) { why = $"not_in_bag: 背包里没有 {rawItem}"; return false; }
				for (int i = 0; i < 58 && i < p.inventory.Length; i++)
				{
					if (p.inventory[i] is { IsAir: false } it && it.type == itemType) { bagSlot = i; break; }
				}
				if (bagSlot < 0) { why = $"not_in_bag: 背包里没有 {Lang.GetItemNameValue(itemType)}"; return false; }
				if (hit.ca.Stations.Count >= MagicStorageCompat.MaxStations)
				{
					why = $"stations_full: 制作单元 ({hit.ca.X},{hit.ca.Y}) 已满 {MagicStorageCompat.MaxStations} 格";
					return false;
				}
				if (hit.ca.Stations.Contains(itemType))
				{
					why = $"already_in_stations: 制作单元 ({hit.ca.X},{hit.ca.Y}) 里已经有 {Lang.GetItemNameValue(itemType)}";
					return false;
				}
			}
			else
			{
				if (hit.ca.Stations.Count == 0) { why = "stations_empty: 制作单元里没有工作台"; return false; }
				itemType = Stash.PickTypeByIds(hit.ca.Stations, rawItem ?? "", out string amb);
				if (itemType < 0) { why = amb; return false; }
				if (itemType == 0 || !hit.ca.Stations.Contains(itemType))
				{
					why = $"station_not_found: 制作单元 ({hit.ca.X},{hit.ca.Y}) 里没有 {rawItem}";
					return false;
				}
				if (ThrowItems.FreeSlots() <= 0)
				{
					why = "bag_full: 背包满了,先腾出 1 格再取工作台";
					return false;
				}
			}

			_deposit = dep;
			_caX = hit.ca.X; _caY = hit.ca.Y;
			_itemType = itemType;
			_itemName = Lang.GetItemNameValue(itemType);
			_bagSlot = bagSlot;
			_remote = hit.portable != null;
			_seq = 0; _waitTicks = 0; _navRetry = 0;
			Outcome = "running"; Reason = "";

			if (_remote || MagicStorageOps.CanInteractTile2x2(p, _caX, _caY))
			{
				DiagLog.Write($"{Log} {(dep ? "放入" : "取出")}工作台 {_itemName}({itemType}) @ ({_caX},{_caY}){(_remote ? " (便携远程)" : "")}");
				Execute(p);
				return true;
			}
			DiagLog.Write($"{Log} 走去制作单元 ({_caX},{_caY})(距{hit.dist}格) {(dep ? "放入" : "取出")} {_itemName}");
			_ph = Ph.Walk;
			RecedingNav.Start(_caX, _caY, RecedingNav.Mode.Reach, -ReachMargin);
			return true;
		}

		public static void Stop(string why = "外部叫停")
		{
			if (!IsRunning) return;
			if (_ph == Ph.Walk) RecedingNav.Stop();
			Finish("stopped", why);
		}

		static void Finish(string outcome, string reason)
		{
			_ph = Ph.Done;
			Outcome = outcome;
			Reason = reason ?? "";
			DiagLog.Write($"{Log} 结束 {outcome}: {reason}");
		}

		public static void Tick()
		{
			if (!IsRunning) return;
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead) { Finish("failed", "player_dead"); return; }

			if (_ph == Ph.Walk)
			{
				if (RecedingNav.Active) return;
				if (!MagicStorageOps.CanInteractTile2x2(p, _caX, _caY))
				{
					if (RecedingNav.LastStop == "stopped" && _navRetry < MaxNavRetry)
					{
						_navRetry++;
						RecedingNav.Start(_caX, _caY, RecedingNav.Mode.Reach, -ReachMargin);
						return;
					}
					Finish("failed", $"走不到制作单元 ({_caX},{_caY}): {RecedingNav.LastStop}");
					return;
				}
				Execute(p);
				return;
			}

			if (_ph == Ph.Wait)
			{
				if (++_waitTicks > WaitTimeoutTicks)
				{
					Finish("failed", "timeout: 等待服务端操作制作单元超时");
					return;
				}
				if (!MagicStorageNet.TryTakeReply<MagicStorageNet.StationReply>(_seq, out var rep)) return;
				if (!rep.Ok)
				{
					Finish("failed", rep.Error);
					return;
				}
				if (_deposit)
				{
					// 服务端已成功放入制作单元,本地安全扣 1 个并同步
					int s = FindBagSlot(p, _itemType, _bagSlot);
					if (s >= 0 && p.inventory[s] is { IsAir: false } it)
					{
						it.stack--;
						if (it.stack <= 0) it.TurnToAir();
						NetMessage.SendData(MessageID.SyncEquipment, -1, -1, null, p.whoAmI, s);
					}
					Terraria.Audio.SoundEngine.PlaySound(SoundID.Grab);
					MagicStorageNet.MaybeRefreshCacheAsync(0);
					Finish("done", $"已将 {_itemName} 放入制作单元 ({_caX},{_caY})");
				}
				else
				{
					if (rep.Withdrawn != null && !rep.Withdrawn.IsAir)
					{
						MagicStorageCompat.PutIntoInventory(p, rep.Withdrawn, out var leftover);
						if (leftover != null && !leftover.IsAir)
							p.QuickSpawnItem(p.GetSource_Misc("aiterra_ms_station"), leftover, leftover.stack);
					}
					Terraria.Audio.SoundEngine.PlaySound(SoundID.Grab);
					MagicStorageNet.MaybeRefreshCacheAsync(0);
					Finish("done", $"已从制作单元 ({_caX},{_caY}) 取出 {_itemName} 到背包");
				}
			}
		}

		static int FindBagSlot(Player p, int type, int prefer)
		{
			if (prefer >= 0 && prefer < p.inventory.Length && p.inventory[prefer] is { IsAir: false } a && a.type == type)
				return prefer;
			for (int i = 0; i < 58 && i < p.inventory.Length; i++)
				if (p.inventory[i] is { IsAir: false } it && it.type == type) return i;
			return -1;
		}

		static void Execute(Player p)
		{
			if (_deposit)
			{
				int s = FindBagSlot(p, _itemType, _bagSlot);
				if (s < 0) { Finish("failed", $"背包里已经没有 {_itemName}"); return; }
				_bagSlot = s;
				if (Main.netMode != NetmodeID.MultiplayerClient)
				{
					if (!MagicStorageCompat.TryGetCraftingAccess(_caX, _caY, out var ca))
					{
						Finish("failed", "crafting_access_not_found");
						return;
					}
					if (!MagicStorageCompat.DepositStationAuthority(ca, p, p.inventory[s], out string err))
					{
						Finish("failed", err);
						return;
					}
					Terraria.Audio.SoundEngine.PlaySound(SoundID.Grab);
					MagicStorageNet.MaybeRefreshCacheAsync(0);
					Finish("done", $"已将 {_itemName} 放入制作单元 ({_caX},{_caY})");
					return;
				}
				var one = p.inventory[s].Clone();
				one.stack = 1;
				one.favorited = false;
				_seq = MagicStorageNet.SendStationDepositAsync(_caX, _caY, one);
				_waitTicks = 0;
				_ph = Ph.Wait;
			}
			else
			{
				if (Main.netMode != NetmodeID.MultiplayerClient)
				{
					if (!MagicStorageCompat.TryGetCraftingAccess(_caX, _caY, out var ca))
					{
						Finish("failed", "crafting_access_not_found");
						return;
					}
					if (!MagicStorageCompat.WithdrawStationAuthority(ca, p, _itemType, out var withdrawn, out string err))
					{
						Finish("failed", err);
						return;
					}
					MagicStorageCompat.PutIntoInventory(p, withdrawn, out var leftover);
					if (leftover != null && !leftover.IsAir)
						p.QuickSpawnItem(p.GetSource_Misc("aiterra_ms_station"), leftover, leftover.stack);
					Terraria.Audio.SoundEngine.PlaySound(SoundID.Grab);
					MagicStorageNet.MaybeRefreshCacheAsync(0);
					Finish("done", $"已从制作单元 ({_caX},{_caY}) 取出 {_itemName} 到背包");
					return;
				}
				_seq = MagicStorageNet.SendStationWithdrawAsync(_caX, _caY, _itemType);
				_waitTicks = 0;
				_ph = Ph.Wait;
			}
		}

		public static string StatusJson()
		{
			return "{"
				+ $"\"outcome\":\"{HttpServerSystem.JsonEscPublic(Outcome)}\""
				+ $",\"running\":{(IsRunning ? "true" : "false")}"
				+ $",\"done\":{(Outcome == "done" ? "true" : "false")}"
				+ $",\"op\":\"{(_deposit ? "deposit" : "withdraw")}\""
				+ $",\"item\":\"{HttpServerSystem.JsonEscPublic(_itemName)}\""
				+ $",\"at\":[{_caX},{_caY}]"
				+ $",\"remote\":{(_remote ? "true" : "false")}"
				+ $",\"reason\":\"{HttpServerSystem.JsonEscPublic(Reason)}\""
				+ "}";
		}

		// ──────── 魔法存储同步合成协调(由 HTTP 线程调用,/craft 扩展) ────────

		public sealed class CraftSyncResult
		{
			public bool Attempted;       // 是否真正在制作单元旁(或便携)尝试执行了合成
			public bool Ok;
			public int Crafted;
			public int Overflow;
			public int InSlot = -1;
			public int FreeSlots;
			public bool ToStorage;
			public bool Remote;
			public string Stop = "";
			public string Error = "";
			public string Hint = "";     // 不在制作单元旁时,若家里制作单元可合出则给坐标提示
			public List<(string Name, int Count, int Prefix)> Made = new();
		}

		// 在 HTTP 线程上调用:同步完成快照查询、配方判定、联机/单机原子合成与背包落位
		public static CraftSyncResult CraftSync(int targetItemId, int amount, bool toStorage, bool explicitMs)
		{
			var res = new CraftSyncResult { ToStorage = toStorage };
			if (!MagicStorageCompat.Loaded || targetItemId <= 0 || amount <= 0)
			{
				res.Error = "no_magic_storage";
				return res;
			}

			var snap = MagicStorageNet.QuerySnapshotSync(includeItems: true);
			if (snap?.Hearts == null || snap.Hearts.Count == 0)
			{
				res.Error = "no_magic_storage_heart";
				return res;
			}

			// 第 1 步(主线程):选定制作单元、校验站位/便携权限、匹配配方与背包材料
			int heartX = -1, heartY = -1, caX = -1, caY = -1;
			int pickedRecipe = -1;
			int bagFree = 0;
			Dictionary<int, int> bagCounts = null;
			string prepError = "";
			string hint = "";
			bool remote = false;
			bool inReach = false;

			bool mainOk = HttpServerSystem.OnMain(() =>
			{
				var p = Main.LocalPlayer;
				if (p == null || !p.active || p.dead) { prepError = "no_player"; return false; }
				bagFree = ThrowItems.FreeSlots();

				var found = MagicStorageOps.FindCraftingAccess(p, snap);
				if (found is not { } hit)
				{
					prepError = "no_crafting_access: 世界里没有可访问的魔法制作单元";
					return false;
				}
				heartX = hit.heart.X; heartY = hit.heart.Y;
				caX = hit.ca.X; caY = hit.ca.Y;
				remote = hit.portable != null;
				inReach = remote || MagicStorageOps.CanInteractTile2x2(p, caX, caY) || hit.dist <= 8;

				var heartCounts = new Dictionary<int, int>();
				foreach (var e in hit.heart.Items) heartCounts[e.Type] = heartCounts.GetValueOrDefault(e.Type) + e.Stack;
				bagCounts = MagicStorageCompat.CollectBagCounts(p);

				// 临时应用制作单元里的工作台,选出目标物品可合成的最佳配方
				p.AdjTiles();
				var restore = MagicStorageCompat.ApplyStationsToPlayer(p, hit.ca.Stations);
				try
				{
					pickedRecipe = PickBestRecipe(p, targetItemId, heartCounts, bagCounts, out string missingDetail);
					if (!inReach)
					{
						if (pickedRecipe >= 0)
							hint = $"家里的魔法制作单元 ({caX},{caY})(距 {hit.dist} 格) 可直接用仓库材料合成 {Lang.GetItemNameValue(targetItemId)},走到旁边再 /craft";
						prepError = pickedRecipe >= 0
							? $"too_far_from_crafting_access: {hint}"
							: $"not_available_in_magic_storage: 离制作单元 ({caX},{caY}) {hit.dist} 格,{missingDetail}";
						return false;
					}
					if (pickedRecipe < 0)
					{
						prepError = string.IsNullOrEmpty(missingDetail) ? "not_available" : missingDetail;
						return false;
					}
				}
				finally
				{
					restore();
				}

				if (!toStorage && bagFree <= 0 && !CanStackIntoBag(p, targetItemId)
					&& !WillFreeBagSlotOnCraft(p, Main.recipe[pickedRecipe], heartCounts))
				{
					prepError = "inventory_full";
					return false;
				}
				return true;
			}, out bool canRun, 3000);

			if (!mainOk) { res.Error = "game_busy"; return res; }
			res.Hint = hint;
			res.Remote = remote;
			res.FreeSlots = bagFree;
			if (!canRun)
			{
				res.Attempted = inReach || explicitMs;
				res.Error = prepError;
				res.Stop = prepError == "inventory_full" ? "inventory_full" : "no_recipe";
				return res;
			}

			res.Attempted = true;

			// 第 2 步:执行合成(单机主线程直跑;联机主线程发包 + HTTP 线程同步等服务端回包 + 主线程落包)
			if (Main.netMode != NetmodeID.MultiplayerClient)
			{
				bool done = HttpServerSystem.OnMain(() =>
				{
					var p = Main.LocalPlayer;
					if (!MagicStorageCompat.TryGetHeart(heartX, heartY, out var heart)) { res.Error = "heart_not_found"; return false; }
					var cr = MagicStorageCompat.CraftAuthority(heart, p, pickedRecipe, amount, toStorage, bagCounts);
					ApplyCraftResultOnClient(p, targetItemId, cr.Crafted, cr.Overflow, cr.Stop, cr.ToPlayer, cr.Made, cr.UsedFromBag, toStorage, res);
					MagicStorageNet.MaybeRefreshCacheAsync(0);
					return true;
				}, out _, 4000);
				if (!done) res.Error = "game_busy";
				return res;
			}

			int seq = 0;
			if (!HttpServerSystem.OnMain(() => { seq = MagicStorageNet.SendCraftAsync(heartX, heartY, pickedRecipe, amount, toStorage, bagCounts); return true; }, out _, 2500))
			{
				res.Error = "game_busy";
				return res;
			}
			var rep = MagicStorageNet.WaitReply<MagicStorageNet.CraftReply>(seq, 4500);
			if (rep == null) { res.Error = "server_timeout"; return res; }
			if (!rep.Ok) { res.Error = rep.Error; return res; }

			if (!HttpServerSystem.OnMain(() =>
			{
				var p = Main.LocalPlayer;
				ApplyCraftResultOnClient(p, targetItemId, rep.Crafted, rep.Overflow, rep.Stop, rep.ToPlayer, rep.Made, rep.UsedFromBag, toStorage, res);
				MagicStorageNet.MaybeRefreshCacheAsync(0);
				return true;
			}, out _, 3000))
			{
				res.Error = "game_busy";
			}
			return res;
		}

		static void ApplyCraftResultOnClient(
			Player p,
			int targetItemId,
			int crafted,
			int serverOverflow,
			string stop,
			List<Item> toPlayer,
			List<(string Name, int Count, int Prefix)> made,
			Dictionary<int, int> usedFromBag,
			bool toStorage,
			CraftSyncResult res)
		{
			if (usedFromBag != null && usedFromBag.Count > 0)
				MagicStorageCompat.DeductBagCounts(p, usedFromBag);

			int bagOverflow = serverOverflow;
			int actuallyReceived = toStorage ? crafted - serverOverflow : 0;
			if (toPlayer != null)
			{
				foreach (var it in toPlayer)
				{
					if (it == null || it.IsAir || it.stack <= 0) continue;
					int put = MagicStorageCompat.PutIntoInventory(p, it, out var leftover);
					actuallyReceived += put;
					if (leftover != null && !leftover.IsAir && leftover.stack > 0)
					{
						p.QuickSpawnItem(p.GetSource_Misc("aiterra_ms_craft"), leftover, leftover.stack);
						bagOverflow += leftover.stack;
					}
				}
			}

			res.Crafted = toStorage ? crafted : Math.Max(0, crafted - bagOverflow);
			res.Overflow = bagOverflow;
			res.Stop = stop ?? "";
			res.Made = new();
			if (made != null)
			{
				foreach (var m in made)
				{
					// 联机服务端默认英文,客户端按本机语言和词条还原中文全名(如「恶魔 永夜刃」)
					string localName = m.Name;
					if (targetItemId > 0)
					{
						var probe = new Item();
						probe.SetDefaults(targetItemId);
						if (m.Prefix > 0) probe.Prefix(m.Prefix);
						localName = ItemNames.Full(probe);
					}
					res.Made.Add((localName, m.Count, m.Prefix));
				}
			}
			res.FreeSlots = ThrowItems.FreeSlots();
			res.InSlot = toStorage ? -1 : PlaceAction.FindSlotById(targetItemId);
			res.Ok = res.Crafted > 0;

			// 同步到 CraftCoordinator 记账与头顶提示(保持全仓库行为一致)
			CraftCoordinator.LastCrafted = res.Crafted;
			CraftCoordinator.LastOverflow = res.Overflow;
			CraftCoordinator.LastStop = res.Stop;
			CraftCoordinator.LastMade.Clear();
			foreach (var m in res.Made) CraftCoordinator.LastMade.Add(new CraftCoordinator.Made(m.Name, m.Count, m.Prefix));

			if (res.Crafted > 0)
			{
				CraftCoordinator.NoteCrafted(targetItemId);
				foreach (var m in res.Made) ActionTags.Count("制作", targetItemId, m.Count, m.Name);
				Terraria.Audio.SoundEngine.PlaySound(SoundID.Grab);
				Recipe.FindRecipes();
				DiagLog.Write($"[craft] 通过魔法存储合成 {CraftCoordinator.MadeNames()} x{res.Crafted}{(toStorage ? " → 核心" : " → 背包")}");
			}
		}

		static bool CanStackIntoBag(Player p, int type)
		{
			var probe = new Item();
			probe.SetDefaults(type);
			if (probe.maxStack <= 1) return false;
			for (int i = 0; i < 50 && i < p.inventory.Length; i++)
				if (p.inventory[i] is { IsAir: false } it && it.type == type && it.stack < it.maxStack) return true;
			return false;
		}

		// 满包时判断是否会通过消耗背包 0~49 里的整格材料(A→B→C 制作链)在合成后腾出至少 1 个空格
		static bool WillFreeBagSlotOnCraft(Player p, Recipe r, Dictionary<int, int> heartCounts)
		{
			if (p == null || r == null) return false;
			var tempHeart = heartCounts != null ? new Dictionary<int, int>(heartCounts) : new Dictionary<int, int>();
			foreach (var need in r.requiredItem)
			{
				if (need == null || need.IsAir || need.stack <= 0) continue;
				long fromHeart = MagicStorageCompat.CountMatching(r, need.type, tempHeart);
				long needFromBag = need.stack - fromHeart;
				if (needFromBag <= 0) continue;
				for (int i = 0; i < 50 && i < p.inventory.Length; i++)
				{
					var it = p.inventory[i];
					if (it == null || it.IsAir) continue;
					if ((it.type == need.type || r.AcceptedByItemGroups(it.type, need.type)) && it.stack <= needFromBag)
						return true;
				}
			}
			return false;
		}

		// 选择最优可合成配方索引(正方向配方优先,同方向选可合轮数最多的)
		static int PickBestRecipe(
			Player p,
			int targetItemId,
			Dictionary<int, int> heartCounts,
			Dictionary<int, int> bagCounts,
			out string missingDetail)
		{
			missingDetail = "";
			bool hasForward = false;
			var candidates = new List<(int idx, Recipe r, bool rev)>();
			for (int i = 0; i < Recipe.numRecipes; i++)
			{
				var r = Main.recipe[i];
				if (r == null || r.Disabled || r.createItem == null || r.createItem.type != targetItemId) continue;
				bool rev = CraftCoordinator.IsReverse(r, targetItemId);
				if (!rev) hasForward = true;
				candidates.Add((i, r, rev));
			}
			if (candidates.Count == 0) { missingDetail = "no_recipe"; return -1; }

			int bestIdx = -1, bestRounds = 0;
			int leastMissingStations = int.MaxValue, leastMissingItems = int.MaxValue;
			string bestMissText = "";

			foreach (var (idx, r, rev) in candidates)
			{
				if (hasForward && rev) continue;
				bool stOk = MagicStorageCompat.RecipeStationsAndConditionsMet(p, r);
				int rounds = MagicStorageCompat.MaxCraftableRounds(r, heartCounts, bagCounts);
				if (stOk && rounds > 0)
				{
					if (rounds > bestRounds) { bestRounds = rounds; bestIdx = idx; }
					continue;
				}
				int missSt = r.requiredTile.Count(t => t >= 0 && (t >= p.adjTile.Length || !p.adjTile[t]));
				var missItems = new List<string>();
				foreach (var need in r.requiredItem)
				{
					if (need == null || need.IsAir || need.stack <= 0) continue;
					long have = MagicStorageCompat.CountMatching(r, need.type, heartCounts) + MagicStorageCompat.CountMatching(r, need.type, bagCounts);
					if (have < need.stack) missItems.Add($"{need.Name}({have}/{need.stack})");
				}
				if (missItems.Count < leastMissingItems || (missItems.Count == leastMissingItems && missSt < leastMissingStations))
				{
					leastMissingItems = missItems.Count;
					leastMissingStations = missSt;
					var parts = new List<string>();
					if (missSt > 0)
					{
						var stNames = r.requiredTile.Where(t => t >= 0 && (t >= p.adjTile.Length || !p.adjTile[t]))
							.Select(t => TileID.Search.ContainsId(t) ? TileID.Search.GetName(t) : t.ToString());
						parts.Add("制作单元缺工作台: " + string.Join("、", stNames));
					}
					if (missItems.Count > 0) parts.Add("仓库+背包缺料: " + string.Join("、", missItems));
					bestMissText = string.Join("; ", parts);
				}
			}
			missingDetail = bestMissText;
			return bestIdx;
		}
	}
}
