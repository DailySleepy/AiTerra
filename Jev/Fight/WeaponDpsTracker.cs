using System;
using System.Collections.Generic;
using System.Linq;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AiTerra
{
	// 【真实扣防 DPS 追踪器】(桥接 Terraria 运行时与 WeaponDpsCore)
	//   - 在 PostUpdate 追踪自动战斗主动使用每把武器的有效耗时（含 channel 持续开火武器）与新生成弹幕的武器归属；
	//   - 在 OnHitNPCWithItem / OnHitNPCWithProj 按最终扣防后伤害 damageDone 累加（剔除仆从/哨兵弹幕）；
	//   - 给 WeaponRotation 提供实测 DPS 校准和自动降权判定；
	//   - 当 ServerConfig.AskHumanWeaponAdviceEnabled 开启且联机存在真人时，仅在明显降权分歧时发一次低频 weapon_advice_needed 事件。
	public static class WeaponDpsTracker
	{
		public static readonly WeaponDpsCore Core = new();

		static readonly int[] _projItem = new int[Main.maxProjectiles];
		static readonly int[] _projIdent = new int[Main.maxProjectiles];
		static readonly int[] _projType = new int[Main.maxProjectiles];
		static readonly int[] _projTime = new int[Main.maxProjectiles];
		static bool _ready;
		static bool _animLast;
		static int _useItemType = -1;
		static int _useLeft;
		static ulong _lastDemoteLogTick;
		static (int weak, int strong) _lastDemoteLogPair;

		public static void Reset()
		{
			Core.Clear();
			_ready = false;
			_animLast = false;
			_useItemType = -1;
			_useLeft = 0;
			_lastDemoteLogTick = 0;
			_lastDemoteLogPair = (0, 0);
		}

		static bool IsTrackedWeapon(Item it) =>
			it != null && !it.IsAir && it.damage > 0 && it.useStyle != 0 && !it.consumable
			&& it.pick == 0 && it.axe == 0 && it.hammer == 0
			&& !SummonUse.IsSummonTool(it) && !DebuffWeapon.Applies(it);

		static bool CurrentTargetIsBoss()
		{
			int t = BossFire.Target >= 0 ? BossFire.Target : Combat.Target;
			if (t >= 0 && t < Main.maxNPCs && Main.npc[t] is { active: true } n)
				return Combat.BossTarget(n);
			for (int i = 0; i < Main.maxNPCs; i++)
				if (Main.npc[i] is { active: true } n2 && n2.boss) return true;
			return false;
		}

		// PostUpdate 调用（ItemCheck 跑完后）
		public static void Observe(Player p)
		{
			if (p == null || !p.active || p.dead) return;
			if (!_ready)
			{
				for (int i = 0; i < Main.maxProjectiles; i++)
				{
					var p0 = Main.projectile[i];
					_projIdent[i] = p0.active ? p0.identity : -1;
					_projType[i] = p0.active ? p0.type : -1;
					_projTime[i] = p0.active ? p0.timeLeft : 0;
					_projItem[i] = -1;
				}
				_ready = true;
			}

			bool fighting = Combat.HoldsHand || BossFire.Target >= 0 || Combat.Target >= 0;
			bool isBoss = CurrentTargetIsBoss();
			var held = p.HeldItem;
			bool validHeld = IsTrackedWeapon(held);
			bool anim = p.itemAnimation > 0;

			// 1. 记录有效出手时间（只在自动战斗交战期间统计）
			if (fighting && validHeld)
			{
				if (WeaponRotation.Channel(held) && (anim || p.channel))
				{
					Core.RecordUsage(held.type, isBoss, 1f);
					_useItemType = held.type;
					_useLeft = 8;
				}
				else if (anim && !_animLast)
				{
					int cycle = Math.Max(1, CombinedHooks.TotalAnimationTime(held.useAnimation, p, held) + 1 + Math.Max(0, held.reuseDelay));
					Core.RecordUsage(held.type, isBoss, cycle);
					_useItemType = held.type;
					_useLeft = Math.Min(70, Math.Max(4, p.itemAnimation + 2));
				}
			}
			_animLast = anim;

			// 2. 给新生成的友方非仆从弹幕打上武器来源标签
			for (int i = 0; i < Main.maxProjectiles; i++)
			{
				var pr = Main.projectile[i];
				int id = pr.active ? pr.identity : -1;
				bool same = id == _projIdent[i] && (!pr.active || pr.type == _projType[i] && pr.timeLeft <= _projTime[i] + 30);
				if (pr.active) _projTime[i] = pr.timeLeft;
				if (same) continue;

				_projIdent[i] = id;
				_projType[i] = pr.active ? pr.type : -1;
				if (!pr.active || pr.owner != p.whoAmI || !pr.friendly || pr.hostile
					|| pr.minion || pr.sentry || ProjectileID.Sets.MinionShot[pr.type] || ProjectileID.Sets.SentryShot[pr.type]
					|| pr.damage <= 0 || pr.type == ProjectileID.TitaniumStormShard)
				{
					_projItem[i] = -1;
					continue;
				}
				if (_useItemType > 0) _projItem[i] = _useItemType;
				else if (validHeld && (anim || p.channel)) _projItem[i] = held.type;
				else _projItem[i] = -1;
			}

			if (_useLeft > 0 && --_useLeft == 0) _useItemType = -1;
		}

		// 近战直接挥砍命中（扣防后 damageDone）
		public static void NoteMeleeHit(Item item, NPC target, int damageDone)
		{
			if (!IsTrackedWeapon(item) || target == null || damageDone <= 0) return;
			bool isBoss = Combat.BossTarget(target);
			Core.RecordHit(item.type, isBoss, damageDone);
		}

		// 弹幕命中（扣防后 damageDone）
		public static void NoteProjHit(Projectile proj, NPC target, int damageDone)
		{
			if (proj == null || target == null || damageDone <= 0) return;
			if (proj.minion || proj.sentry || ProjectileID.Sets.MinionShot[proj.type] || ProjectileID.Sets.SentryShot[proj.type]) return;
			int i = proj.whoAmI;
			if (i < 0 || i >= Main.maxProjectiles || _projIdent[i] != proj.identity) return;
			int itemType = _projItem[i];
			if (itemType <= 0) return;
			bool isBoss = Combat.BossTarget(target);
			Core.RecordHit(itemType, isBoss, damageDone);
		}

		public static bool TryGetEffectiveRatePerFrame(int itemType, NPC target, out float ratePerFrame)
		{
			bool isBoss = target != null && Combat.BossTarget(target);
			if (Core.TryGetDps(itemType, isBoss, out float dps, out _))
			{
				ratePerFrame = dps / 60f;
				return true;
			}
			// 打小怪或目标未知时，若小怪桶没样本则不回退 Boss 桶；打 Boss 时不拿低防小怪 DPS 误导
			ratePerFrame = 0f;
			return false;
		}

		// 供 WeaponRotation.PreferRanked 调用：检查是否应自动降权，并在配置开启且有真人时按冷却发求助事件
		public static bool ShouldDemote(Player p, Item winner, Item challenger, float challengerRatePerFrame, NPC target)
		{
			if (p == null || winner == null || challenger == null || winner.type == challenger.type) return false;
			bool isBoss = target != null && Combat.BossTarget(target);
			bool isPreferred = WeaponPriority.PreferIndex(p, winner.type) < int.MaxValue;
			bool preferOutranked = false;
			if (isPreferred)
			{
				float winRate = TryGetEffectiveRatePerFrame(winner.type, target, out float wr)
					? wr
					: WeaponPriority.EstimatedDps(p, winner) / 60f;
				preferOutranked = WeaponPriority.IsPreferOutranked(p, winner, winRate, challenger, challengerRatePerFrame);
			}
			bool winnerPinned = WeaponRotation.OnlyItem == winner.type || (isPreferred && !preferOutranked);
			bool canAsk = ServerConfig.AskHumanWeaponAdviceEnabled
				&& Main.netMode == NetmodeID.MultiplayerClient
				&& TeamStatus.HasHumanOnline();

			bool demote = Core.ShouldDemote(
				winner.type,
				challenger.type,
				challengerRatePerFrame * 60f,
				isBoss,
				winnerPinned,
				canAsk,
				Main.GameUpdateCount,
				out var advice,
				out string reason);

			if (demote)
			{
				ulong now = Main.GameUpdateCount;
				var pair = (winner.type, challenger.type);
				if (pair != _lastDemoteLogPair || now - _lastDemoteLogTick >= 300)
				{
					_lastDemoteLogPair = pair;
					_lastDemoteLogTick = now;
					DiagLog.Write($"[weapon_dps] 自动降权 {winner.Name} → 改用 {challenger.Name} ({(isBoss ? "Boss" : "小怪")}): {reason}");
				}
			}

			if (advice != null)
			{
				string weakName = Lang.GetItemNameValue(advice.WeakType);
				string strongName = Lang.GetItemNameValue(advice.StrongType);
				string humans = string.Join("、", TeamStatus.HumanNames());
				string json = "{"
					+ "\"weak\":\"" + HttpServerSystem.JsonEscPublic(weakName) + "\","
					+ "\"weak_id\":" + advice.WeakType + ","
					+ "\"weak_dps\":" + advice.WeakDps.ToString("0.0") + ","
					+ "\"strong\":\"" + HttpServerSystem.JsonEscPublic(strongName) + "\","
					+ "\"strong_id\":" + advice.StrongType + ","
					+ "\"strong_dps\":" + advice.StrongDps.ToString("0.0") + ","
					+ "\"boss\":" + (advice.IsBoss ? "true" : "false") + ","
					+ "\"humans\":\"" + HttpServerSystem.JsonEscPublic(humans) + "\""
					+ "}";
				EventBus.Emit("weapon_advice_needed", json);
				DiagLog.Write($"[weapon_dps] 触发武器求助事件: {weakName}({advice.WeakDps:0}/s) vs {strongName}({advice.StrongDps:0}/s), 真人: {humans}");
			}

			return demote;
		}

		public static List<object> SnapshotObjects() =>
			Core.Snapshot().Select(x => (object)new
			{
				id = x.itemType,
				name = Lang.GetItemNameValue(x.itemType),
				scope = x.isBoss ? "boss" : "mob",
				dps = Math.Round(x.dps, 1),
				seconds = Math.Round(x.seconds, 1),
				hits = x.hits,
				demoted = x.demoted,
			}).ToList();
	}

	public class WeaponDpsSystem : ModSystem
	{
		public override void OnWorldLoad() => WeaponDpsTracker.Reset();
	}
}
