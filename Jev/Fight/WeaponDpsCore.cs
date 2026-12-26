using System;
using System.Collections.Generic;
using System.Linq;

namespace AiTerra
{
	// 【真实扣防 DPS 核心算法】(纯 C#，零 tML 依赖，供运行期和离线单测共用)
	// 记录每把武器在实际战斗中的“扣防后最终伤害 ÷ 实际占用战斗时间(秒)”，
	// 并在优先表排前面的武器实测 DPS 显著低于候选同职业武器时，自动降权切换。
	public sealed class WeaponDpsCore
	{
		public struct Bucket
		{
			public float ActiveTicks;
			public float DamageDone;
			public int Hits;
		}

		public sealed class AdviceNotice
		{
			public int WeakType;
			public float WeakDps;
			public int StrongType;
			public float StrongDps;
			public bool IsBoss;
		}

		// 至少累计 2 秒有效输出才认为样本可靠；每满 30 秒衰减一半以适应换装/换防御目标
		public float MinSampleTicks { get; set; } = 120f;
		public float DecayTicks { get; set; } = 1800f;
		// 优先表前位实测 DPS 低于候选的 60% 即自动降权；若候选未测够，前位低于候选预估 45% 时放行试用采样
		public float DemoteRatio { get; set; } = 0.60f;
		public float ProbeRatio { get; set; } = 0.45f;
		// 求助真人的全局冷却(15 分钟 = 54000 帧)
		public ulong AdviceCooldownTicks { get; set; } = 54000UL;

		readonly Dictionary<(int itemType, bool boss), Bucket> _stats = new();
		readonly Dictionary<(int weak, int strong), ulong> _askedPairs = new();
		readonly HashSet<(int itemType, bool boss)> _demoted = new();
		ulong _lastAdviceTick;

		public void Clear()
		{
			_stats.Clear();
			_askedPairs.Clear();
			_demoted.Clear();
			_lastAdviceTick = 0;
		}

		public void RecordUsage(int itemType, bool isBoss, float ticks)
		{
			if (itemType <= 0 || ticks <= 0f) return;
			var key = (itemType, isBoss);
			_stats.TryGetValue(key, out var b);
			b.ActiveTicks += ticks;
			if (b.ActiveTicks >= DecayTicks)
			{
				b.ActiveTicks *= 0.5f;
				b.DamageDone *= 0.5f;
				b.Hits = Math.Max(1, b.Hits / 2);
			}
			_stats[key] = b;
		}

		public void RecordHit(int itemType, bool isBoss, int damageDone)
		{
			if (itemType <= 0 || damageDone <= 0) return;
			var key = (itemType, isBoss);
			_stats.TryGetValue(key, out var b);
			b.DamageDone += damageDone;
			b.Hits++;
			_stats[key] = b;
		}

		public bool TryGetDps(int itemType, bool isBoss, out float dps, out float sampleSeconds)
		{
			if (_stats.TryGetValue((itemType, isBoss), out var b) && b.ActiveTicks >= MinSampleTicks)
			{
				dps = b.DamageDone * 60f / Math.Max(1f, b.ActiveTicks);
				sampleSeconds = b.ActiveTicks / 60f;
				return true;
			}
			// Boss 桶还没采够时，退一步看小怪桶（只在不要求高防精度的场合由调用方决定）
			dps = 0f;
			sampleSeconds = _stats.TryGetValue((itemType, isBoss), out var b2) ? b2.ActiveTicks / 60f : 0f;
			return false;
		}

		public float SampleTicks(int itemType, bool isBoss) =>
			_stats.TryGetValue((itemType, isBoss), out var b) ? b.ActiveTicks : 0f;

		public bool IsDemoted(int itemType, bool isBoss) => _demoted.Contains((itemType, isBoss));

		// 判断优先表里排在前面的 winner 是否应被自动降权让位给排在后面的 challenger。
		// winnerLockedOrPreferred=true（如真人明确 prefer/only）时绝不降权。
		// 返回 true = 自动降权，改用 challenger；advice 非空表示满足条件可发一次低频求助事件。
		public bool ShouldDemote(
			int winnerType,
			int challengerType,
			float challengerEstimatedDps,
			bool isBoss,
			bool winnerLockedOrPreferred,
			bool canAskHuman,
			ulong nowTick,
			out AdviceNotice advice,
			out string reason)
		{
			advice = null;
			reason = "";
			if (winnerLockedOrPreferred || winnerType <= 0 || challengerType <= 0 || winnerType == challengerType)
				return false;

			if (!TryGetDps(winnerType, isBoss, out float winDps, out _))
				return false;

			// 情形 1：双方都有足够实测样本 → 直接比真实扣防 DPS
			if (TryGetDps(challengerType, isBoss, out float chalDps, out _))
			{
				if (chalDps > 0f && winDps < chalDps * DemoteRatio)
				{
					_demoted.Add((winnerType, isBoss));
					reason = $"实测DPS {winDps:0}/s < 候选 {chalDps:0}/s × {DemoteRatio:0.##}";
					if (canAskHuman && CanEmitAdvice(winnerType, challengerType, nowTick))
					{
						_lastAdviceTick = nowTick;
						_askedPairs[(winnerType, challengerType)] = nowTick;
						advice = new AdviceNotice
						{
							WeakType = winnerType,
							WeakDps = winDps,
							StrongType = challengerType,
							StrongDps = chalDps,
							IsBoss = isBoss,
						};
					}
					return true;
				}
				_demoted.Remove((winnerType, isBoss));
				return false;
			}

			// 情形 2：winner 实测 DPS 明显极低，而 challenger 还没采够样本 → 允许临时试用采样，避免死锁
			if (challengerEstimatedDps > 0f && winDps < challengerEstimatedDps * ProbeRatio)
			{
				reason = $"实测DPS偏低({winDps:0}/s),放行候选采样(估{challengerEstimatedDps:0}/s)";
				return true;
			}

			return false;
		}

		bool CanEmitAdvice(int weakType, int strongType, ulong nowTick)
		{
			if (_askedPairs.ContainsKey((weakType, strongType))) return false;
			if (_lastAdviceTick > 0 && nowTick >= _lastAdviceTick && nowTick - _lastAdviceTick < AdviceCooldownTicks) return false;
			return true;
		}

		public List<(int itemType, bool isBoss, float dps, float seconds, int hits, bool demoted)> Snapshot()
		{
			var list = new List<(int, bool, float, float, int, bool)>();
			foreach (var kv in _stats)
			{
				if (kv.Value.ActiveTicks < 15f) continue;
				float dps = kv.Value.DamageDone * 60f / Math.Max(1f, kv.Value.ActiveTicks);
				list.Add((kv.Key.itemType, kv.Key.boss, dps, kv.Value.ActiveTicks / 60f, kv.Value.Hits, _demoted.Contains(kv.Key)));
			}
			return list.OrderByDescending(x => x.Item3).ToList();
		}
	}
}
