using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【MagicStorage (魔法存储) 弱依赖反射桥接层】
	// 不写 modReferences,没装 MagicStorage 时零影响。兼容 MagicStorage v0.7.x (已按 v0.7.0.11 源码逐项核对反射签名)。
	// 多人联机中:权威库存查询、存取、合成与制作单元工作台操作由 MagicStorageNet 发包在服务端经本类执行,
	// 彻底规避 MagicStorage 客户端未开 UI 时 ServerStorageResult 触发 NRE 以及 DepositStation 覆写 Main.mouseItem 的问题。
	public static class MagicStorageCompat
	{
		const string ModName = "MagicStorage";
		const string Log = "[ms]";
		public const int MaxStations = 45;

		// ──────── 反射缓存(随 Mod 实例切换自动失效重建) ────────
		static Mod _boundMod;
		static bool _initOk;

		static Type _tComponent;          // MagicStorage.Components.TEStorageComponent
		static Type _tHeart;              // MagicStorage.Components.TEStorageHeart
		static Type _tStorageAccess;      // MagicStorage.Components.TEStorageAccess
		static Type _tRemoteAccess;       // MagicStorage.Components.TERemoteAccess
		static Type _tCraftingAccess;     // MagicStorage.Components.TECraftingAccess
		static Type _tStorageUnit;        // MagicStorage.Components.TEStorageUnit
		static Type _tCreativeUnit;       // MagicStorage.Components.TECreativeStorageUnit
		static Type _tNetHelper;          // MagicStorage.NetHelper
		static Type _tSecurity;           // MagicStorage.Common.Systems.SecuritySystem
		static Type _tLocator;            // MagicStorage.Items.Locator
		static Type _tPortableAccess;     // MagicStorage.Items.PortableAccess
		static Type _tPortableCraft;      // MagicStorage.Items.PortableCraftingAccess

		static FieldInfo _fAssignedNetwork;        // TEStorageComponent.assignedNetwork (internal int)
		static FieldInfo _fStorageName;            // TEStorageHeart.storageName (public string)
		static FieldInfo _fStations;               // TECraftingAccess.stations (public List<Item>)
		static PropertyInfo _pIsAlive;             // TEStorageHeart.IsAlive
		static PropertyInfo _pUnitCapacity;        // TEStorageUnit.Capacity
		static PropertyInfo _pUnitNumItems;        // TEStorageUnit.NumItems
		static PropertyInfo _pUnitInactive;        // TEAbstractStorageUnit.Inactive
		static MethodInfo _mUnitGetItems;          // TEAbstractStorageUnit.GetItems()
		static MethodInfo _mGetHeart;              // TEStorageComponent.GetHeart()
		static MethodInfo _mGetStorageUnits;       // TEStorageHeart.GetStorageUnits()
		static MethodInfo _mDepositItem;           // TEStorageHeart.DepositItem(Item)
		static MethodInfo _mWithdraw;              // TEStorageHeart.Withdraw(Item, bool)
		static MethodInfo _mStartUpdateQueue;      // NetHelper.StartUpdateQueue()
		static MethodInfo _mProcessUpdateQueue;    // NetHelper.ProcessUpdateQueue()
		static MethodInfo _mSendTEUpdate;          // NetHelper.SendTEUpdate(int, Point16)
		static MethodInfo _mSendRefreshItems;      // NetHelper.SendRefreshNetworkItems(Point16, bool, IEnumerable<int>)
		static MethodInfo _mCanAccess;             // SecuritySystem.CanPlayerAccessImmediately(Player, int)
		static MethodInfo _mCreateAccessContext;   // SecuritySystem.CreateAccessContext(int)
		static PropertyInfo _pLocatorLocation;     // Locator.Location
		static MethodInfo _mCanRemoteConnect;      // PortableAccess.PlayerCanBeRemotelyConnectedToStorage(Player, Point16)
		static MethodInfo _mGetEffectiveRange;     // PortableAccess.GetEffectiveRange(out float, out int)

		static int _tileCraftingAccess = -1;
		static int _itemSnowEmulator = -1;
		static int _itemBiomeGlobe = -1;

		public static bool Loaded => ModLoader.HasMod(ModName) && EnsureBound();

		static bool EnsureBound()
		{
			if (!ModLoader.TryGetMod(ModName, out Mod mod) || mod?.Code == null)
			{
				_boundMod = null;
				_initOk = false;
				return false;
			}
			if (ReferenceEquals(_boundMod, mod)) return _initOk;
			_boundMod = mod;
			_initOk = false;
			try
			{
				var asm = mod.Code;
				_tComponent = asm.GetType("MagicStorage.Components.TEStorageComponent");
				_tHeart = asm.GetType("MagicStorage.Components.TEStorageHeart");
				_tStorageAccess = asm.GetType("MagicStorage.Components.TEStorageAccess");
				_tRemoteAccess = asm.GetType("MagicStorage.Components.TERemoteAccess");
				_tCraftingAccess = asm.GetType("MagicStorage.Components.TECraftingAccess");
				_tStorageUnit = asm.GetType("MagicStorage.Components.TEStorageUnit");
				_tCreativeUnit = asm.GetType("MagicStorage.Components.TECreativeStorageUnit");
				_tNetHelper = asm.GetType("MagicStorage.NetHelper");
				_tSecurity = asm.GetType("MagicStorage.Common.Systems.SecuritySystem");
				_tLocator = asm.GetType("MagicStorage.Items.Locator");
				_tPortableAccess = asm.GetType("MagicStorage.Items.PortableAccess");
				_tPortableCraft = asm.GetType("MagicStorage.Items.PortableCraftingAccess");

				const BindingFlags AnyInst = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
				const BindingFlags AnyStat = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

				if (_tComponent == null || _tHeart == null || _tStorageUnit == null)
				{
					DiagLog.Write($"{Log} 反射绑定失败: 缺少核心类型");
					return false;
				}

				_fAssignedNetwork = _tComponent.GetField("assignedNetwork", AnyInst);
				_mGetHeart = _tComponent.GetMethod("GetHeart", AnyInst, null, Type.EmptyTypes, null);

				_fStorageName = _tHeart.GetField("storageName", AnyInst);
				_pIsAlive = _tHeart.GetProperty("IsAlive", AnyInst);
				_mGetStorageUnits = _tHeart.GetMethod("GetStorageUnits", AnyInst, null, Type.EmptyTypes, null);
				_mDepositItem = _tHeart.GetMethod("DepositItem", AnyInst, null, new[] { typeof(Item) }, null);
				_mWithdraw = _tHeart.GetMethod("Withdraw", AnyInst, null, new[] { typeof(Item), typeof(bool) }, null);

				_pUnitCapacity = _tStorageUnit.GetProperty("Capacity", AnyInst);
				_pUnitNumItems = _tStorageUnit.GetProperty("NumItems", AnyInst);
				_pUnitInactive = _tStorageUnit.BaseType?.GetProperty("Inactive", AnyInst) ?? _tStorageUnit.GetProperty("Inactive", AnyInst);
				_mUnitGetItems = _tStorageUnit.GetMethod("GetItems", AnyInst, null, Type.EmptyTypes, null);

				_fStations = _tCraftingAccess?.GetField("stations", AnyInst);

				_mStartUpdateQueue = _tNetHelper?.GetMethod("StartUpdateQueue", AnyStat, null, Type.EmptyTypes, null);
				_mProcessUpdateQueue = _tNetHelper?.GetMethod("ProcessUpdateQueue", AnyStat, null, Type.EmptyTypes, null);
				_mSendTEUpdate = _tNetHelper?.GetMethod("SendTEUpdate", AnyStat, null, new[] { typeof(int), typeof(Point16) }, null);
				_mSendRefreshItems = _tNetHelper?.GetMethod("SendRefreshNetworkItems", AnyStat, null, new[] { typeof(Point16), typeof(bool), typeof(IEnumerable<int>) }, null);

				_mCanAccess = _tSecurity?.GetMethod("CanPlayerAccessImmediately", AnyStat, null, new[] { typeof(Player), typeof(int) }, null);
				_mCreateAccessContext = _tSecurity?.GetMethod("CreateAccessContext", AnyStat, null, new[] { typeof(int) }, null);

				_pLocatorLocation = _tLocator?.GetProperty("Location", AnyInst);
				_mCanRemoteConnect = _tPortableAccess?.GetMethod("PlayerCanBeRemotelyConnectedToStorage", AnyStat, null, new[] { typeof(Player), typeof(Point16) }, null);
				_mGetEffectiveRange = _tPortableAccess?.GetMethod("GetEffectiveRange", AnyInst);

				_tileCraftingAccess = mod.TryFind<ModTile>("CraftingAccess", out var mt) ? mt.Type : -1;
				_itemSnowEmulator = mod.TryFind<ModItem>("SnowBiomeEmulator", out var mi1) ? mi1.Type : -1;
				_itemBiomeGlobe = mod.TryFind<ModItem>("BiomeGlobe", out var mi2) ? mi2.Type : -1;

				_initOk = _mGetHeart != null && _mGetStorageUnits != null && _mDepositItem != null && _mWithdraw != null;
				DiagLog.Write($"{Log} 反射绑定{(_initOk ? "成功" : "不完整")} (v{mod.Version})");
			}
			catch (Exception e)
			{
				DiagLog.Write($"{Log} 反射绑定异常: {e.Message}");
				_initOk = false;
			}
			return _initOk;
		}

		// ──────── 轻量数据模型 ────────

		public sealed class StoredEntry
		{
			public int Type { get; set; }
			public int Stack { get; set; }
			public int Prefix { get; set; }
		}

		public sealed class CraftingAccessInfo
		{
			public int X { get; set; }
			public int Y { get; set; }
			public int HeartX { get; set; }
			public int HeartY { get; set; }
			public List<int> Stations { get; set; } = new();
		}

		public sealed class HeartInfo
		{
			public int X { get; set; }
			public int Y { get; set; }
			public string Name { get; set; } = "";
			public int Capacity { get; set; }
			public int Used { get; set; }
			public int Free => Math.Max(0, Capacity - Used);
			public bool HasCreative { get; set; }
			// 所有可用来存取此核心的入口(包含核心自身、TEStorageAccess、TERemoteAccess、TECraftingAccess)
			public List<int[]> Accesses { get; set; } = new();
			public List<CraftingAccessInfo> CraftAccesses { get; set; } = new();
			public List<StoredEntry> Items { get; set; } = new();
		}

		public sealed class WorldSnapshot
		{
			public bool Loaded { get; set; }
			public bool Live { get; set; }
			public bool Truncated { get; set; }
			public List<HeartInfo> Hearts { get; set; } = new();
		}

		public sealed class PortableInfo
		{
			public bool IsCrafting;
			public int Slot;          // 0..57 背包; -1 表示在虚空袋中
			public bool InVoidBag;
			public int ItemType;
			public string ItemName = "";
			public int TargetX;
			public int TargetY;
			public bool Bound => TargetX >= 0 && TargetY >= 0;
			public bool InRange;
			public bool Unlimited;
		}

		public sealed class CraftResult
		{
			public int Crafted;
			public int Overflow;
			public string Stop = "";
			public List<Item> ToPlayer = new();
			public List<(string Name, int Count, int Prefix)> Made = new();
			public Dictionary<int, int> UsedFromBag = new(); // 供联机校验/记录用
		}

		// ──────── 权限上下文与访问判断 ────────

		public static bool CanAccess(object component, Player player)
		{
			if (component == null) return false;
			try
			{
				int netId = _fAssignedNetwork?.GetValue(component) is int n ? n : -1;
				if (netId < 0) return true;
				if (player == null || _mCanAccess == null) return false;
				return _mCanAccess.Invoke(null, new object[] { player, netId }) is true;
			}
			catch { return false; }
		}

		public static IDisposable EnterAccessContext(Player player)
		{
			if (_mCreateAccessContext == null || player == null) return null;
			try { return _mCreateAccessContext.Invoke(null, new object[] { player.whoAmI }) as IDisposable; }
			catch { return null; }
		}

		// ──────── 便携远程存取(保护不误存 + 远程范围判定) ────────

		// Stash.BodyOnly 使用:便携存取/制作核心、定位器永远留身上(和虚空袋同级)
		public static bool IsPortableOrLocator(Item it)
		{
			if (it?.ModItem == null || !Loaded || _tLocator == null) return false;
			return _tLocator.IsInstanceOfType(it.ModItem);
		}

		public static List<PortableInfo> FindPortables(Player p)
		{
			var list = new List<PortableInfo>();
			if (!Loaded || p == null || _tPortableAccess == null || _pLocatorLocation == null) return list;

			void Check(Item it, int slot, bool voidBag)
			{
				if (it?.ModItem == null || !_tPortableAccess.IsInstanceOfType(it.ModItem)) return;
				var loc = _pLocatorLocation.GetValue(it.ModItem) is Point16 pt ? pt : Point16.NegativeOne;
				bool isCraft = _tPortableCraft != null && _tPortableCraft.IsInstanceOfType(it.ModItem);
				bool unlimited = false;
				try
				{
					if (_mGetEffectiveRange != null)
					{
						var args = new object[] { 0f, 0 };
						bool limited = _mGetEffectiveRange.Invoke(it.ModItem, args) is true;
						unlimited = !limited;
					}
				}
				catch { }
				bool inRange = false;
				if (loc.X >= 0 && loc.Y >= 0)
				{
					try
					{
						inRange = unlimited || (_mCanRemoteConnect?.Invoke(null, new object[] { p, loc }) is true);
					}
					catch { inRange = false; }
				}
				list.Add(new PortableInfo
				{
					IsCrafting = isCraft,
					Slot = slot,
					InVoidBag = voidBag,
					ItemType = it.type,
					ItemName = it.Name,
					TargetX = loc.X,
					TargetY = loc.Y,
					InRange = inRange,
					Unlimited = unlimited,
				});
			}

			for (int i = 0; i < 58 && i < p.inventory.Length; i++) Check(p.inventory[i], i, false);
			if (p.useVoidBag() && p.bank4?.item != null)
				foreach (var it in p.bank4.item) Check(it, -1, true);
			return list;
		}

		// 找到当前可用的便携存取核心(优先无限距离、已绑定、在范围内)。制作便携核心可打开制作单元,但便携存取需绑定核心或制作单元所属核心
		public static PortableInfo BestPortableStorage(Player p, int? preferHeartX = null, int? preferHeartY = null)
		{
			var all = FindPortables(p).Where(x => x.Bound && x.InRange).ToList();
			if (all.Count == 0) return null;
			if (preferHeartX is int hx && preferHeartY is int hy)
			{
				var exact = all.FirstOrDefault(x => !x.IsCrafting && x.TargetX == hx && x.TargetY == hy);
				if (exact != null) return exact;
			}
			// 优先直接绑定存储核心的便携存取器,其次便携制作器(其绑定的是制作单元,同样连着核心)
			return all.OrderBy(x => x.IsCrafting ? 1 : 0).ThenByDescending(x => x.Unlimited).FirstOrDefault();
		}

		public static PortableInfo BestPortableCrafting(Player p, int? preferCaX = null, int? preferCaY = null)
		{
			var all = FindPortables(p).Where(x => x.IsCrafting && x.Bound && x.InRange).ToList();
			if (all.Count == 0) return null;
			if (preferCaX is int cx && preferCaY is int cy)
			{
				var exact = all.FirstOrDefault(x => x.TargetX == cx && x.TargetY == cy);
				if (exact != null) return exact;
			}
			return all.OrderByDescending(x => x.Unlimited).FirstOrDefault();
		}

		// ──────── 扫描世界 TileEntity(单机/服务端权威,客户端为已加载区块视图) ────────

		public static WorldSnapshot ScanWorld(Player player, bool includeItems = true)
		{
			var snap = new WorldSnapshot
			{
				Loaded = Loaded,
				Live = Main.netMode != NetmodeID.MultiplayerClient,
			};
			if (!snap.Loaded) return snap;

			var byPos = new Dictionary<(int x, int y), HeartInfo>();
			var accesses = new List<(object te, Point16 pos, bool isCraft)>();

			try
			{
				foreach (var kv in TileEntity.ByPosition)
				{
					var te = kv.Value;
					if (te == null) continue;
					if (_tHeart.IsInstanceOfType(te))
					{
						if (_pIsAlive?.GetValue(te) is false) continue;
						if (player != null && !CanAccess(te, player)) continue;
						var info = ReadHeart(te, includeItems);
						if (info != null) byPos[(info.X, info.Y)] = info;
					}
					else if ((_tStorageAccess != null && _tStorageAccess.IsInstanceOfType(te))
						|| (_tRemoteAccess != null && _tRemoteAccess.IsInstanceOfType(te)))
					{
						bool isCraft = _tCraftingAccess != null && _tCraftingAccess.IsInstanceOfType(te);
						accesses.Add((te, te.Position, isCraft));
					}
				}

				foreach (var (te, pos, isCraft) in accesses)
				{
					object heart = null;
					try { heart = _mGetHeart.Invoke(te, null); } catch { }
					if (heart is not TileEntity hte) continue;
					if (!byPos.TryGetValue((hte.Position.X, hte.Position.Y), out var hinfo)) continue;
					if (player != null && !CanAccess(te, player)) continue;

					if (!hinfo.Accesses.Any(a => a[0] == pos.X && a[1] == pos.Y))
						hinfo.Accesses.Add(new[] { (int)pos.X, (int)pos.Y });

					if (isCraft)
					{
						var stations = new List<int>();
						if (_fStations?.GetValue(te) is List<Item> list)
						{
							foreach (var st in list)
								if (st != null && !st.IsAir) stations.Add(st.type);
						}
						hinfo.CraftAccesses.Add(new CraftingAccessInfo
						{
							X = pos.X,
							Y = pos.Y,
							HeartX = hinfo.X,
							HeartY = hinfo.Y,
							Stations = stations,
						});
					}
				}
			}
			catch (Exception e)
			{
				DiagLog.Write($"{Log} ScanWorld 异常: {e.Message}");
			}

			snap.Hearts = byPos.Values.ToList();
			return snap;
		}

		static HeartInfo ReadHeart(object heart, bool includeItems)
		{
			if (heart is not TileEntity te) return null;
			var info = new HeartInfo
			{
				X = te.Position.X,
				Y = te.Position.Y,
				Name = _fStorageName?.GetValue(heart) as string ?? "",
			};
			info.Accesses.Add(new[] { info.X, info.Y });

			var agg = includeItems ? new Dictionary<(int type, int prefix), int>() : null;
			try
			{
				if (_mGetStorageUnits.Invoke(heart, null) is IEnumerable units)
				{
					foreach (var u in units)
					{
						if (u == null) continue;
						if (_tCreativeUnit != null && _tCreativeUnit.IsInstanceOfType(u))
						{
							info.HasCreative = true;
							continue; // 创意单元会枚举全游戏物品,不计入普通容量和普通库存列表
						}
						if (!_tStorageUnit.IsInstanceOfType(u)) continue;
						bool inactive = _pUnitInactive?.GetValue(u) is true;
						int cap = _pUnitCapacity?.GetValue(u) is int c ? c : 0;
						int used = _pUnitNumItems?.GetValue(u) is int n ? n : 0;
						if (!inactive) info.Capacity += cap;
						info.Used += used;
						if (!includeItems) continue;
						if (_mUnitGetItems?.Invoke(u, null) is IEnumerable items)
						{
							foreach (var o in items)
							{
								if (o is not Item it || it.IsAir || it.stack <= 0) continue;
								var key = (it.type, (int)it.prefix);
								agg[key] = agg.GetValueOrDefault(key) + it.stack;
							}
						}
					}
				}
			}
			catch (Exception e)
			{
				DiagLog.Write($"{Log} ReadHeart({info.X},{info.Y}) 异常: {e.Message}");
			}

			if (agg != null)
			{
				foreach (var kv in agg.OrderByDescending(x => x.Value))
					info.Items.Add(new StoredEntry { Type = kv.Key.type, Prefix = kv.Key.prefix, Stack = kv.Value });
			}
			return info;
		}

		public static bool TryGetHeart(int x, int y, out object heart)
		{
			heart = null;
			if (!Loaded) return false;
			if (!TileEntity.ByPosition.TryGetValue(new Point16(x, y), out var te) || te == null) return false;
			if (_tHeart.IsInstanceOfType(te))
			{
				if (_pIsAlive?.GetValue(te) is false) return false;
				heart = te;
				return true;
			}
			if (_tComponent.IsInstanceOfType(te))
			{
				try
				{
					var h = _mGetHeart.Invoke(te, null);
					if (h != null && _tHeart.IsInstanceOfType(h) && _pIsAlive?.GetValue(h) is not false)
					{
						heart = h;
						return true;
					}
				}
				catch { }
			}
			return false;
		}

		public static bool TryGetCraftingAccess(int x, int y, out object ca)
		{
			ca = null;
			if (!Loaded || _tCraftingAccess == null) return false;
			if (!TileEntity.ByPosition.TryGetValue(new Point16(x, y), out var te) || te == null) return false;
			if (!_tCraftingAccess.IsInstanceOfType(te)) return false;
			ca = te;
			return true;
		}

		public static object GetHeartOf(object component)
		{
			if (!Loaded || component == null || !_tComponent.IsInstanceOfType(component)) return null;
			try { return _mGetHeart.Invoke(component, null); }
			catch { return null; }
		}

		// ──────── 广播刷新辅助(服务端/单机) ────────

		static void StartUpdateQueue() { try { _mStartUpdateQueue?.Invoke(null, null); } catch { } }
		static void ProcessUpdateQueue() { try { _mProcessUpdateQueue?.Invoke(null, null); } catch { } }

		static void SendTEUpdate(TileEntity te)
		{
			if (Main.netMode != NetmodeID.Server || te == null) return;
			try { _mSendTEUpdate?.Invoke(null, new object[] { te.ID, te.Position }); }
			catch (Exception e) { DiagLog.Write($"{Log} SendTEUpdate 异常: {e.Message}"); }
		}

		static void RefreshNetwork(object heart, bool forceFull, IEnumerable<int> types)
		{
			if (Main.netMode != NetmodeID.Server || heart is not TileEntity hte) return;
			try { _mSendRefreshItems?.Invoke(null, new object[] { hte.Position, forceFull, types }); }
			catch (Exception e) { DiagLog.Write($"{Log} SendRefreshNetworkItems 异常: {e.Message}"); }
		}

		// ──────── 核心存入 / 取出(单机与服务端权威执行) ────────

		// 批量存入 items(就地修改各 Item.stack,没存下的保留在 item 中)。返回实际存入明细
		public static List<(int type, int stack, string name)> DepositItemsAuthority(object heart, Player player, List<Item> items)
		{
			var moved = new List<(int type, int stack, string name)>();
			if (!Loaded || heart == null || items == null || items.Count == 0) return moved;
			if (player != null && !CanAccess(heart, player)) return moved;

			var changedTypes = new HashSet<int>();
			using var _ = EnterAccessContext(player);
			bool server = Main.netMode == NetmodeID.Server;
			if (server) StartUpdateQueue();
			try
			{
				foreach (var it in items)
				{
					if (it == null || it.IsAir || it.stack <= 0) continue;
					int type = it.type, before = it.stack;
					string name = it.Name;
					_mDepositItem.Invoke(heart, new object[] { it });
					int after = it.IsAir ? 0 : it.stack;
					int deposited = before - after;
					if (deposited > 0)
					{
						changedTypes.Add(type);
						moved.Add((type, deposited, name));
					}
				}
			}
			finally
			{
				if (server) ProcessUpdateQueue();
			}
			if (server && changedTypes.Count > 0) RefreshNetwork(heart, false, changedTypes);
			return moved;
		}

		// 从核心按 type (+ 可选 prefix, <0 表示不限词条) 取出最多 count 个。返回实际取出的 Item 列表
		public static List<Item> WithdrawAuthority(object heart, Player player, int type, int count, int prefix = -1)
		{
			var result = new List<Item>();
			if (!Loaded || heart == null || type <= 0 || count <= 0) return result;
			if (player != null && !CanAccess(heart, player)) return result;

			int left = count;
			using var _ = EnterAccessContext(player);
			bool server = Main.netMode == NetmodeID.Server;
			if (server) StartUpdateQueue();
			try
			{
				// 先枚举核心里该 type 实际存在的各 prefix(因为 heart.Withdraw 按 ItemData.Matches 严格匹配 prefix)
				var prefixes = new List<int>();
				if (prefix >= 0) prefixes.Add(prefix);
				else
				{
					var seen = new HashSet<int>();
					if (_mGetStorageUnits.Invoke(heart, null) is IEnumerable units)
					{
						foreach (var u in units)
						{
							if (u == null || !_tStorageUnit.IsInstanceOfType(u)) continue;
							if (_tCreativeUnit != null && _tCreativeUnit.IsInstanceOfType(u)) continue;
							if (_mUnitGetItems?.Invoke(u, null) is not IEnumerable items) continue;
							foreach (var o in items)
							{
								if (o is Item it && !it.IsAir && it.type == type && seen.Add(it.prefix))
									prefixes.Add(it.prefix);
							}
						}
					}
					if (prefixes.Count == 0) prefixes.Add(0);
				}

				foreach (int pf in prefixes)
				{
					if (left <= 0) break;
					var probe = new Item();
					probe.SetDefaults(type);
					if (pf > 0) probe.Prefix(pf);
					probe.stack = left;
					if (_mWithdraw.Invoke(heart, new object[] { probe, false }) is Item got && !got.IsAir && got.stack > 0)
					{
						left -= got.stack;
						result.Add(got);
					}
				}
			}
			finally
			{
				if (server) ProcessUpdateQueue();
			}
			if (server && result.Count > 0) RefreshNetwork(heart, false, new[] { type });
			return result;
		}

		// ──────── 制作单元工作台放入 / 取出(单机与服务端权威执行) ────────

		public static bool DepositStationAuthority(object ca, Player player, Item item, out string err)
		{
			err = "";
			if (!Loaded || ca is not TileEntity te || item == null || item.IsAir) { err = "invalid_args"; return false; }
			if (player != null && !CanAccess(ca, player)) { err = "access_denied"; return false; }
			if (_fStations?.GetValue(ca) is not List<Item> stations) { err = "no_stations_field"; return false; }
			if (stations.Count >= MaxStations) { err = $"stations_full: 制作单元已放满 {MaxStations} 个工作台"; return false; }
			if (stations.Any(s => s != null && !s.IsAir && s.type == item.type))
			{
				err = $"already_in_stations: 制作单元里已经有 {item.Name}";
				return false;
			}
			var copy = item.Clone();
			copy.stack = 1;
			copy.favorited = false;
			stations.Add(copy);
			item.stack--;
			if (item.stack <= 0) item.TurnToAir();

			if (Main.netMode == NetmodeID.Server)
			{
				SendTEUpdate(te);
				if (GetHeartOf(ca) is { } h) RefreshNetwork(h, true, null);
			}
			return true;
		}

		public static bool WithdrawStationAuthority(object ca, Player player, int type, out Item withdrawn, out string err)
		{
			withdrawn = null;
			err = "";
			if (!Loaded || ca is not TileEntity te || type <= 0) { err = "invalid_args"; return false; }
			if (player != null && !CanAccess(ca, player)) { err = "access_denied"; return false; }
			if (_fStations?.GetValue(ca) is not List<Item> stations) { err = "no_stations_field"; return false; }
			int idx = stations.FindIndex(s => s != null && !s.IsAir && s.type == type);
			if (idx < 0) { err = "station_not_found: 制作单元里没有 " + Lang.GetItemNameValue(type); return false; }
			withdrawn = stations[idx].Clone();
			stations.RemoveAt(idx);

			if (Main.netMode == NetmodeID.Server)
			{
				SendTEUpdate(te);
				if (GetHeartOf(ca) is { } h) RefreshNetwork(h, true, null);
			}
			return true;
		}

		// ──────── 制作单元工作台/环境模拟(用于配方校验) ────────

		// 把 TECraftingAccess.stations 里的工作台临时叠加到 player.adjTile / adjWater / ZoneSnow / ZoneGraveyard 等字段,
		// 返回 restore 委托用于还原(不破坏玩家本来的环境判定)。兼容单机、客户端和服务端。
		public static Action ApplyStationsToPlayer(Player player, IEnumerable<int> stationTypes)
		{
			if (player == null) return () => { };
			bool[] savedAdj = (bool[])player.adjTile.Clone();
			bool savedWater = player.adjWater, savedLava = player.adjLava, savedHoney = player.adjHoney, savedShimmer = player.adjShimmer;
			bool savedSnow = player.ZoneSnow, savedGrave = player.ZoneGraveyard, savedAlch = player.alchemyTable;

			try
			{
				if (_tileCraftingAccess >= 0 && _tileCraftingAccess < player.adjTile.Length)
					player.adjTile[_tileCraftingAccess] = true;

				if (stationTypes != null)
				{
					foreach (int itemType in stationTypes)
					{
						if (itemType <= 0) continue;
						var probe = new Item();
						probe.SetDefaults(itemType);
						ApplyOneStation(player, probe);
					}
				}
			}
			catch (Exception e) { DiagLog.Write($"{Log} ApplyStationsToPlayer 异常: {e.Message}"); }

			return () =>
			{
				Array.Copy(savedAdj, player.adjTile, savedAdj.Length);
				player.adjWater = savedWater;
				player.adjLava = savedLava;
				player.adjHoney = savedHoney;
				player.adjShimmer = savedShimmer;
				player.ZoneSnow = savedSnow;
				player.ZoneGraveyard = savedGrave;
				player.alchemyTable = savedAlch;
			};
		}

		static void ApplyOneStation(Player player, Item item)
		{
			if (item == null || item.IsAir) return;
			bool[] adj = player.adjTile;
			if (item.createTile >= TileID.Dirt && item.createTile < adj.Length)
			{
				int t = item.createTile;
				adj[t] = true;
				switch (t)
				{
					case TileID.GlassKiln:
					case TileID.Hellforge:
						adj[TileID.Furnaces] = true;
						break;
					case TileID.AdamantiteForge:
						adj[TileID.Furnaces] = true;
						adj[TileID.Hellforge] = true;
						break;
					case TileID.MythrilAnvil:
						adj[TileID.Anvils] = true;
						break;
					case TileID.BewitchingTable:
					case TileID.Tables2:
						adj[TileID.Tables] = true;
						break;
					case TileID.AlchemyTable:
						adj[TileID.Bottles] = true;
						adj[TileID.Tables] = true;
						player.alchemyTable = true;
						break;
					case TileID.Tombstones:
						player.ZoneGraveyard = true;
						break;
				}
				if (t is TileID.WorkBenches or TileID.Tables or TileID.Tables2) adj[TileID.Chairs] = true;

				try { TileLoader.AdjTiles(player, t); } catch { }

				if (t < TileID.Sets.CountsAsWaterSource.Length && TileID.Sets.CountsAsWaterSource[t]) player.adjWater = true;
				if (t < TileID.Sets.CountsAsLavaSource.Length && TileID.Sets.CountsAsLavaSource[t]) player.adjLava = true;
				if (t < TileID.Sets.CountsAsHoneySource.Length && TileID.Sets.CountsAsHoneySource[t]) player.adjHoney = true;
				if (t < TileID.Sets.CountsAsShimmerSource.Length && TileID.Sets.CountsAsShimmerSource[t]) player.adjShimmer = true;
				if (adj[TileID.Tombstones]) player.ZoneGraveyard = true;
			}

			int id = item.type;
			if (id == ItemID.WaterBucket || id == ItemID.BottomlessBucket || id == _itemBiomeGlobe) player.adjWater = true;
			if (id == ItemID.LavaBucket || id == ItemID.BottomlessLavaBucket || id == _itemBiomeGlobe) player.adjLava = true;
			if (id == ItemID.HoneyBucket || id == ItemID.BottomlessHoneyBucket || id == _itemBiomeGlobe) player.adjHoney = true;
			if (id == ItemID.BottomlessShimmerBucket) player.adjShimmer = true;
			if (id == _itemSnowEmulator || id == _itemBiomeGlobe) player.ZoneSnow = true;
			if (id == _itemBiomeGlobe && _itemBiomeGlobe > 0)
			{
				adj[TileID.Campfire] = true;
				adj[TileID.DemonAltar] = true;
				player.ZoneGraveyard = true;
			}
		}

		// 检查制作单元里的工作台集合是否满足某个 tile 需求
		public static bool StationsHaveTile(Player p, IEnumerable<int> stationTypes, int wantTile)
		{
			if (wantTile < 0 || p == null || wantTile >= p.adjTile.Length) return false;
			var restore = ApplyStationsToPlayer(p, stationTypes);
			try { return p.adjTile[wantTile]; }
			finally { restore(); }
		}

		// ──────── 魔法存储合成(单机与服务端原子执行) ────────

		// 判断某配方在当前 player 环境(含已叠加的制作单元工作台)下,工作台与条件是否满足
		public static bool RecipeStationsAndConditionsMet(Player p, Recipe r)
		{
			if (r == null || r.Disabled) return false;
			foreach (int tile in r.requiredTile)
				if (tile >= 0 && (tile >= p.adjTile.Length || !p.adjTile[tile])) return false;
			// 服务端上 r.Conditions 部分条件依赖 Main.LocalPlayer;客户端已经预先校过条件,服务端侧仅校验工作台即可
			if (Main.netMode != NetmodeID.Server)
			{
				foreach (var cond in r.Conditions)
					if (!cond.IsMet()) return false;
			}
			return true;
		}

		// 计算某配方在核心库存 + 可选背包库存下最多能合成多少轮
		public static int MaxCraftableRounds(Recipe r, Dictionary<int, int> heartCounts, Dictionary<int, int> bagCounts)
		{
			if (r == null || r.Disabled || r.createItem == null || r.createItem.IsAir) return 0;
			int maxRounds = int.MaxValue;
			foreach (var need in r.requiredItem)
			{
				if (need == null || need.IsAir || need.stack <= 0) continue;
				long have = CountMatching(r, need.type, heartCounts) + (bagCounts != null ? CountMatching(r, need.type, bagCounts) : 0);
				int rounds = (int)Math.Min(int.MaxValue, have / need.stack);
				if (rounds < maxRounds) maxRounds = rounds;
				if (maxRounds == 0) return 0;
			}
			return maxRounds == int.MaxValue ? 0 : maxRounds;
		}

		public static long CountMatching(Recipe r, int needType, Dictionary<int, int> counts)
		{
			if (counts == null || counts.Count == 0) return 0;
			long sum = 0;
			foreach (var kv in counts)
			{
				if (kv.Value <= 0) continue;
				if (kv.Key == needType || r.AcceptedByItemGroups(kv.Key, needType)) sum += kv.Value;
			}
			return sum;
		}

		// 在单机或服务端原子执行合成:
		//   1) 优先从 heart 扣除每轮材料,不够的从 bagItems (玩家传入的可用背包/虚空袋材料池) 补足;
		//   2) 若某轮扣料不足,自动把本轮从 heart 已取出的物品 DepositItem 回滚;
		//   3) 生成产物(Prefix(-1) + OnCraft),toStorage=true 直接存入核心,否则放入 ToPlayer 返回给客户端入背包。
		public static CraftResult CraftAuthority(
			object heart,
			Player player,
			int recipeIndex,
			int targetAmount,
			bool toStorage,
			Dictionary<int, int> bagAvailable)
		{
			var res = new CraftResult();
			if (!Loaded || heart == null || player == null) { res.Stop = "no_heart"; return res; }
			if (recipeIndex < 0 || recipeIndex >= Recipe.numRecipes) { res.Stop = "bad_recipe"; return res; }
			if (!CanAccess(heart, player)) { res.Stop = "access_denied"; return res; }

			var recipe = Main.recipe[recipeIndex];
			if (recipe == null || recipe.Disabled || recipe.createItem == null || recipe.createItem.IsAir)
			{
				res.Stop = "no_recipe";
				return res;
			}

			int perCraft = Math.Max(1, recipe.createItem.stack);
			int wantRounds = (targetAmount + perCraft - 1) / perCraft;
			var heartInfo = ReadHeart(heart, includeItems: true);
			var heartCounts = new Dictionary<int, int>();
			if (heartInfo != null)
				foreach (var e in heartInfo.Items) heartCounts[e.Type] = heartCounts.GetValueOrDefault(e.Type) + e.Stack;

			var bagLeft = bagAvailable != null ? new Dictionary<int, int>(bagAvailable) : new Dictionary<int, int>();
			var changedTypes = new HashSet<int>();

			using var _ = EnterAccessContext(player);
			bool server = Main.netMode == NetmodeID.Server;
			if (server) StartUpdateQueue();
			try
			{
				for (int round = 0; round < wantRounds; round++)
				{
					// 先做本轮扣料规划(确定每项从核心扣哪些 type、从背包补哪些 type)
					var planHeart = new List<(int type, int stack)>();
					var planBag = new List<(int type, int stack)>();
					var tempHeart = new Dictionary<int, int>(heartCounts);
					var tempBag = new Dictionary<int, int>(bagLeft);
					bool enough = true;

					foreach (var need in recipe.requiredItem)
					{
						if (need == null || need.IsAir || need.stack <= 0) continue;
						int rem = need.stack;
						// 先匹配精确同 type,再匹配 RecipeGroup 同组物品;先核心后背包
						rem = AllocateFromPool(recipe, need.type, rem, tempHeart, planHeart);
						if (rem > 0) rem = AllocateFromPool(recipe, need.type, rem, tempBag, planBag);
						if (rem > 0) { enough = false; break; }
					}
					if (!enough)
					{
						res.Stop = res.Crafted > 0 ? "no_more_materials" : "no_recipe";
						break;
					}

					// 实际从核心扣除(失败则回滚本轮)
					var pulled = new List<Item>();
					bool pullOk = true;
					foreach (var (t, stk) in planHeart)
					{
						var got = WithdrawNoBroadcast(heart, t, stk);
						int gotSum = got.Sum(x => x.stack);
						pulled.AddRange(got);
						if (gotSum < stk) { pullOk = false; break; }
					}
					if (!pullOk)
					{
						foreach (var it in pulled)
							if (it != null && !it.IsAir) _mDepositItem.Invoke(heart, new object[] { it });
						res.Stop = res.Crafted > 0 ? "no_more_materials" : "concurrent_shortage";
						break;
					}

					// 提交本轮计数更新
					heartCounts = tempHeart;
					bagLeft = tempBag;
					foreach (var (t, _) in planHeart) changedTypes.Add(t);
					foreach (var (t, stk) in planBag) res.UsedFromBag[t] = res.UsedFromBag.GetValueOrDefault(t) + stk;

					// 产出物品
					var made = recipe.createItem.Clone();
					made.Prefix(-1);
					int madeStack = made.stack;
					try { RecipeLoader.OnCraft(made, recipe, new Item()); } catch { }
					string fullName = ItemNames.Full(made);
					int pf = made.prefix;

					if (toStorage)
					{
						int before = made.stack;
						_mDepositItem.Invoke(heart, new object[] { made });
						int stored = before - (made.IsAir ? 0 : made.stack);
						if (stored > 0) changedTypes.Add(recipe.createItem.type);
						res.Crafted += madeStack;
						res.Made.Add((fullName, madeStack, pf));
						if (!made.IsAir && made.stack > 0)
						{
							// 核心放不下的溢出部分交给玩家
							res.Overflow += made.stack;
							res.ToPlayer.Add(made);
						}
					}
					else
					{
						res.Crafted += madeStack;
						res.Made.Add((fullName, madeStack, pf));
						res.ToPlayer.Add(made);
					}
				}
			}
			finally
			{
				if (server) ProcessUpdateQueue();
			}

			if (server && changedTypes.Count > 0) RefreshNetwork(heart, false, changedTypes);
			return res;
		}

		static int AllocateFromPool(Recipe recipe, int needType, int rem, Dictionary<int, int> pool, List<(int type, int stack)> plan)
		{
			if (rem <= 0) return 0;
			// 精确匹配优先
			if (pool.TryGetValue(needType, out int exact) && exact > 0)
			{
				int take = Math.Min(rem, exact);
				pool[needType] = exact - take;
				plan.Add((needType, take));
				rem -= take;
			}
			if (rem <= 0) return 0;
			foreach (int k in pool.Keys.ToList())
			{
				if (rem <= 0) break;
				if (k == needType || pool[k] <= 0) continue;
				if (!recipe.AcceptedByItemGroups(k, needType)) continue;
				int take = Math.Min(rem, pool[k]);
				pool[k] -= take;
				plan.Add((k, take));
				rem -= take;
			}
			return rem;
		}

		// 已处于 AccessContext + UpdateQueue 内时使用的底层取料
		static List<Item> WithdrawNoBroadcast(object heart, int type, int count)
		{
			var result = new List<Item>();
			int left = count;
			var prefixes = new List<int>();
			var seen = new HashSet<int>();
			if (_mGetStorageUnits.Invoke(heart, null) is IEnumerable units)
			{
				foreach (var u in units)
				{
					if (u == null || !_tStorageUnit.IsInstanceOfType(u)) continue;
					if (_tCreativeUnit != null && _tCreativeUnit.IsInstanceOfType(u)) continue;
					if (_mUnitGetItems?.Invoke(u, null) is not IEnumerable items) continue;
					foreach (var o in items)
						if (o is Item it && !it.IsAir && it.type == type && seen.Add(it.prefix)) prefixes.Add(it.prefix);
				}
			}
			if (prefixes.Count == 0) prefixes.Add(0);
			foreach (int pf in prefixes)
			{
				if (left <= 0) break;
				var probe = new Item();
				probe.SetDefaults(type);
				if (pf > 0) probe.Prefix(pf);
				probe.stack = left;
				if (_mWithdraw.Invoke(heart, new object[] { probe, false }) is Item got && !got.IsAir && got.stack > 0)
				{
					left -= got.stack;
					result.Add(got);
				}
			}
			return result;
		}

		// ──────── 客户端背包辅工具(扣料/入包 + 同步) ────────

		public static Dictionary<int, int> CollectBagCounts(Player p)
		{
			var d = new Dictionary<int, int>();
			if (p == null) return d;
			void Add(Item it) { if (it != null && !it.IsAir && it.stack > 0) d[it.type] = d.GetValueOrDefault(it.type) + it.stack; }
			for (int i = 0; i < 58 && i < p.inventory.Length; i++) Add(p.inventory[i]);
			if (p.useVoidBag() && p.bank4?.item != null)
				foreach (var it in p.bank4.item) Add(it);
			return d;
		}

		// 扣背包/虚空袋材料优先级:先 10~49 非收藏格 → 虚空袋非收藏格 → 0~9/50~57 非收藏格 → 兜底收藏格;
		// 同优先级内无词条(prefix==0)优先于带词条装备,避免误吃热键栏主力武器或收藏装备
		public static void DeductBagCounts(Player p, Dictionary<int, int> used)
		{
			if (p == null || used == null || used.Count == 0) return;
			bool voidOn = p.useVoidBag() && p.bank4?.item != null;

			void TakeInv(int type, ref int left, int start, int end, bool fav, bool noPrefixOnly)
			{
				for (int i = start; i < end && i < p.inventory.Length && left > 0; i++)
				{
					var it = p.inventory[i];
					if (it == null || it.IsAir || it.type != type || it.favorited != fav) continue;
					if (noPrefixOnly && it.prefix != 0) continue;
					int take = Math.Min(left, it.stack);
					it.stack -= take;
					left -= take;
					if (it.stack <= 0) it.TurnToAir();
					if (Main.netMode == NetmodeID.MultiplayerClient)
						NetMessage.SendData(MessageID.SyncEquipment, -1, -1, null, p.whoAmI, i);
				}
			}

			void TakeVoid(int type, ref int left, bool fav, bool noPrefixOnly)
			{
				if (!voidOn) return;
				for (int i = 0; i < p.bank4.item.Length && left > 0; i++)
				{
					var it = p.bank4.item[i];
					if (it == null || it.IsAir || it.type != type || it.favorited != fav) continue;
					if (noPrefixOnly && it.prefix != 0) continue;
					int take = Math.Min(left, it.stack);
					it.stack -= take;
					left -= take;
					if (it.stack <= 0) it.TurnToAir();
				}
			}

			foreach (var kv in used)
			{
				int type = kv.Key, left = kv.Value;
				foreach (bool fav in new[] { false, true })
				{
					foreach (bool noPrefix in new[] { true, false })
					{
						if (left <= 0) break;
						TakeInv(type, ref left, 10, 50, fav, noPrefix);
						TakeVoid(type, ref left, fav, noPrefix);
						TakeInv(type, ref left, 50, 58, fav, noPrefix);
						TakeInv(type, ref left, 0, 10, fav, noPrefix);
					}
				}
			}
		}

		// 把物品放进背包 0~49(先叠同种未满堆,再放 10~49 空格,最后热键栏),返回实际收入数量并同步装备槽
		public static int PutIntoInventory(Player p, Item src, out Item leftover)
		{
			leftover = null;
			if (p == null || src == null || src.IsAir || src.stack <= 0) return 0;
			int orig = src.stack;
			int left = orig;

			// 仅非词条/可堆叠物先并堆
			if (src.maxStack > 1)
			{
				for (int s = 0; s < 50 && left > 0; s++)
				{
					var it = p.inventory[s];
					if (it == null || it.IsAir || it.type != src.type || it.prefix != src.prefix || it.stack >= it.maxStack) continue;
					int add = Math.Min(it.maxStack - it.stack, left);
					it.stack += add;
					left -= add;
					if (Main.netMode == NetmodeID.MultiplayerClient)
						NetMessage.SendData(MessageID.SyncEquipment, -1, -1, null, p.whoAmI, s);
				}
			}

			foreach (int s in Enumerable.Range(10, 40).Concat(Enumerable.Range(0, 10)))
			{
				if (left <= 0) break;
				if (p.inventory[s] != null && !p.inventory[s].IsAir) continue;
				var copy = src.Clone();
				copy.stack = Math.Min(left, Math.Max(1, copy.maxStack));
				copy.favorited = false;
				p.inventory[s] = copy;
				left -= copy.stack;
				if (Main.netMode == NetmodeID.MultiplayerClient)
					NetMessage.SendData(MessageID.SyncEquipment, -1, -1, null, p.whoAmI, s);
			}

			if (left > 0)
			{
				leftover = src.Clone();
				leftover.stack = left;
			}
			return orig - left;
		}
	}
}
