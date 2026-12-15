using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Collections.Specialized;

namespace AiTerra
{
	// 【建场地时让短任务插队】(12-06 鱼 #5:补平台、建大平台期间发 /home_stash 或 /nav,建造被整座停成
	// stopped(外部叫停)—— /home_stash 回城前要 Halt.All;没停的时候 /nav 又被施工下一步的寻路顶掉。背包满了也没法回城清)。
	// 现在施工在跑时这几个请求先把施工暂停(Arena.Suspend:蓝图和进度留着,Halt 也停不掉暂停的),再照常执行:
	//   · /home_stash、/stash、/stash_take:做成(outcome done)了自动接着建;没做成就一直暂停着。请求里 "arena_resume":false 不自动接着建;
	//   · /nav_recede、/nav2/go、/recall:不自动接着建(人走开多半有别的事),要接着建发 /arena_build {"resume":true}。
	// 插队的请求被拒(4xx/5xx,比如 boss 在场 home_stash 回 409)就马上接着建,当没发生过。
	// 回包里加 "arena":"…" 说清楚暂停了哪座、怎么接着建。在 HttpServerSystem.Dispatch 里 StashGuard 后面调
	public static class ArenaYield
	{
		static readonly Dictionary<string, (string name, bool auto)> Paths = new()
		{
			["/home_stash"] = ("home_stash", true),
			["/stash"] = ("stash", true),
			["/stash_take"] = ("stash_take", true),
			["/nav_recede"] = ("nav", false),
			["/nav2/go"] = ("nav", false),
			["/recall"] = ("recall", false),
		};

		[ThreadStatic] static bool _inner;

		// 不是插队的请求、或施工没在跑:null(照常分发)。否则暂停施工 → 再分发一遍这个请求 → 按结果收尾
		public static (int Status, string Body)? Wrap(string path, string payload, NameValueCollection query)
		{
			if (_inner || path == null || !Paths.TryGetValue(path, out var who)) return null;
			bool auto = who.auto && !NoAutoResume(payload);
			string note = "";
			if (!HttpServerSystem.OnMain(() => Arena.IsRunning && Arena.Suspend(who.name, auto, out note), out bool paused, 2500) || !paused) return null;
			(int Status, string Body) r;
			_inner = true;
			try { r = HttpServerSystem.Dispatch(path, payload, query); }
			catch { HttpServerSystem.OnMain(() => Arena.Resume("插队的请求出错,撤销暂停", out _), out bool _, 2500); throw; }
			finally { _inner = false; }
			if (r.Status >= 300)
			{
				// 插队的没接上:撤销暂停,施工照旧
				string back = "";
				HttpServerSystem.OnMain(() => Arena.Resume($"{path} 被拒({r.Status}),撤销暂停", out back), out bool _, 2500);
				DiagLog.Write($"[arena-yield] {path} 回 {r.Status},施工撤销暂停接着建");
				return (r.Status, Append(r.Body, "arena", $"{path} 没执行,建场地没暂停、照旧在建"));
			}
			Arena.SuspendArmed = true;
			DiagLog.Write($"[arena-yield] {path} 插队:{note}");
			EventBus.Emit("arena_paused", "{\"by\":\"" + HttpServerSystem.JsonEscPublic(path) + "\",\"auto_resume\":" + (auto ? "true" : "false")
				+ ",\"text\":\"" + HttpServerSystem.JsonEscPublic(note) + "\"}");
			return (r.Status, Append(r.Body, "arena", note));
		}

		static bool NoAutoResume(string payload)
		{
			try
			{
				using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload);
				return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("arena_resume", out var v) && v.ValueKind == JsonValueKind.False;
			}
			catch { return false; }
		}

		// 往 JSON 对象回包末尾加一个字符串字段(不是对象就原样返回)
		internal static string Append(string body, string key, string text)
		{
			string b = (body ?? "").TrimEnd();
			if (!b.StartsWith("{") || !b.EndsWith("}")) return body;
			string field = "\"" + key + "\":\"" + HttpServerSystem.JsonEscPublic(text) + "\"";
			string head = b.Substring(0, b.Length - 1).TrimEnd();
			return head.EndsWith("{") ? head + field + "}" : head + "," + field + "}";
		}
	}
}
