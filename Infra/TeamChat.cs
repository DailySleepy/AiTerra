using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.Chat;
using Terraria.ID;
using Terraria.Localization;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace AiTerra;

// 【两个 AI 在游戏聊天里对话】(11-12 主播:同机联机,大肥鱼和 Claude 要能自由交流,观众在画面里也看得到)。
//   发:POST /chat {"text":"..."}。联机时走原版客户端聊天(服务器广播,所有人聊天栏和头顶气泡都有,带角色名);
//       单机只在本地显示。开头的 / 去掉,免得被服务器当成聊天命令。
//   收:原版客户端显示别人的聊天走 ChatHelper.DisplayMessage(text, color, 发言人编号)。挂在那儿,
//       发言人是别的玩家(不是自己、不是服务器 255)就记一条 player_chat 事件 {from, who, text}。
//       主播自己在某个窗口里打字也算那个角色说的话。
//   限频(防两个 AI 互相回话停不下来、刷屏烧 token):同一个客户端两句至少隔 12 秒,两分钟内最多 5 句。
//   超了先排队(最多 3 句,到点自动发,回 queued:true),排满才返回 429(11-16)。
//   【同时出语音】(11-19 主播新需求):真发出去的那一刻由发话方把同一句 POST 给 overlay /say(priority=chat 插队),
//   收到队友的不发。可选 "say":"念的版本" / "say":"" 或 "voice":false 不念。细节和开关见 ChatVoice.cs、/chat_voice。
public class TeamChat : ModSystem
{
	public const int MinGapMs = 12000;
	public const int WindowMs = 120000;
	public const int MaxInWindow = 5;
	public const int MaxLen = 200;

	static readonly Queue<long> _sent = new();
	static readonly Queue<(string Text, string Say)> _pending = new();   // Say:语音版(null 照原文念,"" 不念)
	public const int MaxPending = 3;

	// 排队的句子到点就发(本机主线程)
	public override void PostUpdateEverything()
	{
		if (Main.dedServ) return;
		string next = null, nextSay = null;
		long now = EventBus.NowMs();
		lock (_sent)
		{
			if (_pending.Count == 0) return;
			while (_sent.Count > 0 && now - _sent.Peek() > WindowMs) _sent.Dequeue();
			long wait = Math.Max(_lastMs + MinGapMs - now, _sent.Count >= MaxInWindow ? _sent.Peek() + WindowMs - now : 0);
			if (wait > 0) return;
			(next, nextSay) = _pending.Dequeue();
			_sent.Enqueue(now); _lastMs = now;
		}
		var p = Main.LocalPlayer;
		if (Main.gameMenu || p == null || !p.active) { lock (_sent) _pending.Clear(); return; }
		bool mp = Main.netMode == NetmodeID.MultiplayerClient;
		if (mp) { ChatLog.MarkAgent(next); ChatHelper.SendChatMessageFromClient(new ChatMessage(next)); }   // 先报服务器"这句是 /chat 发的"(对话记录不标手打,11-19)
		else Main.NewText($"<{p.name}> {next}");
		string voice = ChatVoice.Speak(next, nextSay, p.name, mp);   // 不阻塞:HTTP 在线程池上发
		DiagLog.Write($"[chat] 排队的发出去了(语音 {voice}): {next}");
		EventBus.Emit("chat_sent", "{\"text\":\"" + HttpServerSystem.JsonEscPublic(next) + "\",\"queued\":true,\"voice\":\"" + voice + "\"}");
	}
	static long _lastMs;

	public override void Load()
	{
		if (Main.dedServ) return;
		On_ChatHelper.DisplayMessage += OnDisplay;
		On_ChatHelper.SendChatMessageFromClient += OnSendChat;
	}

	public override void Unload()
	{
		if (Main.dedServ) return;
		On_ChatHelper.DisplayMessage -= OnDisplay;
		On_ChatHelper.SendChatMessageFromClient -= OnSendChat;
	}

	// ---- @编号 自动展开为 @角色名（输入框实时展开 + 发送前兜底，受 ServerConfig.MentionRouting 控制）----
	// 输入框中：数字后跟任意非数字/非英文字母（空格、标点、中文）即展开，避免打 @10 时提前展开 @1
	// 发送前：数字后只要不是数字/英文字母（含行尾、中文、空格、标点）即展开，同时跳过邮箱等前面紧贴字母数字的情况
	static readonly Regex InlineMentionRe = new(@"(?<![A-Za-z0-9_])[@＠]([1-9]\d*)([^\dA-Za-z_])", RegexOptions.Compiled);
	static readonly Regex SendMentionRe = new(@"(?<![A-Za-z0-9_])[@＠]([1-9]\d*)(?![0-9A-Za-z_])", RegexOptions.Compiled);
	// 匹配原版/tML 物品链接 [i:ID]、[i/p前缀:ID]、[i/s数量:ID]、[i/dBase64:ID] 及 BetterExperience [itemhover/t:ID]
	// Base64 含 '/'、'+'、'='，故选项部分匹配到 ':' 或 ']' 为止
	static readonly Regex ItemLinkRe = new(@"\[(?:i|itemhover)(?:/([^:\]]+))?:(\d+)\]", RegexOptions.Compiled | RegexOptions.IgnoreCase);
	static readonly string[] AllMentionAliases = { "all", "所有人", "大家", "全体" };
	static readonly string MpLastPath = Path.Combine(
		Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
		"My Games", "Terraria", "AiTerra-MP", "mp-last.json");
	static Dictionary<int, string> _mpAliasCache = new();
	static DateTime _mpAliasMtime = DateTime.MinValue;
	static long _mpAliasCheckedMs;

	static List<string> GetOnlinePlayerNames(bool includeSelf)
	{
		var list = new List<string>();
		var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		for (int i = 0; i < Main.maxPlayers; i++)
		{
			if (!includeSelf && i == Main.myPlayer) continue;
			var pl = Main.player[i];
			if (pl != null && pl.active && !string.IsNullOrWhiteSpace(pl.name))
			{
				string nm = pl.name.Trim();
				if (seen.Add(nm)) list.Add(nm);
			}
		}
		return list;
	}

	internal static Dictionary<int, string> GetMentionMap(bool forceRefresh = false)
	{
		// 单人模式没有联机队友，不展开也不显示旧 mp-last.json
		if (Main.netMode != NetmodeID.MultiplayerClient)
			return new Dictionary<int, string>();

		// 实时收集当前房间内所有在线玩家（含自己，保证全房间 @1/@2 编号一致）
		var onlineList = GetOnlinePlayerNames(includeSelf: true);
		if (onlineList.Count == 0) return new Dictionary<int, string>();
		var onlineSet = new HashSet<string>(onlineList, StringComparer.OrdinalIgnoreCase);

		long now = EventBus.NowMs();
		if (forceRefresh || now - _mpAliasCheckedMs >= 2000)
		{
			_mpAliasCheckedMs = now;
			try
			{
				if (File.Exists(MpLastPath))
				{
					var mtime = File.GetLastWriteTimeUtc(MpLastPath);
					if (forceRefresh || mtime != _mpAliasMtime)
					{
						var map = new Dictionary<int, string>();
						using var doc = JsonDocument.Parse(File.ReadAllText(MpLastPath));
						if (doc.RootElement.TryGetProperty("Ai", out var aiEl) && aiEl.ValueKind == JsonValueKind.Array)
						{
							int idx = 1;
							foreach (var item in aiEl.EnumerateArray())
							{
								if (item.TryGetProperty("Name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String)
								{
									string nm = (nameEl.GetString() ?? "").Trim();
									if (nm.Length > 0) map[idx] = nm;
								}
								idx++;
							}
						}
						_mpAliasCache = map;
						_mpAliasMtime = mtime;
					}
				}
				else if (_mpAliasCache.Count > 0)
				{
					_mpAliasCache = new();
					_mpAliasMtime = DateTime.MinValue;
				}
			}
			catch { /* 忽略读取失败，走在线玩家顺序兜底 */ }
		}

		// 以当前在线玩家为准：优先沿用 mp-last.json 的固定编号，仅保留真正已在线的；其余在线玩家顺延编号
		var result = new Dictionary<int, string>();
		var assigned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		int maxIdx = 0;
		foreach (var kv in _mpAliasCache)
		{
			if (onlineSet.Contains(kv.Value))
			{
				result[kv.Key] = kv.Value;
				assigned.Add(kv.Value);
				if (kv.Key > maxIdx) maxIdx = kv.Key;
			}
		}
		int nextIdx = maxIdx + 1;
		foreach (var nm in onlineList)
		{
			if (assigned.Contains(nm)) continue;
			while (result.ContainsKey(nextIdx)) nextIdx++;
			result[nextIdx++] = nm;
		}
		return result;
	}

	static string ExpandMentions(string text, Regex re)
	{
		if (string.IsNullOrEmpty(text) || text[0] == '/' || (text.IndexOf('@') < 0 && text.IndexOf('＠') < 0)) return text;
		var map = GetMentionMap();
		if (map.Count == 0) return text;
		return re.Replace(text, m =>
		{
			if (int.TryParse(m.Groups[1].Value, out int idx) && map.TryGetValue(idx, out string name) && !string.IsNullOrEmpty(name))
				return "@" + name + (m.Groups.Count > 2 ? m.Groups[2].Value : "");
			return m.Value;
		});
	}

	static bool IsAsciiWordChar(char c) => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_';

	static bool IsMentionBoundary(string text, int endIdx, string matched)
	{
		if (endIdx >= text.Length) return true;
		if (matched.Length > 0 && IsAsciiWordChar(matched[matched.Length - 1]))
			return !IsAsciiWordChar(text[endIdx]);
		return true;
	}

	static bool IsMentionStopChar(char c) => char.IsWhiteSpace(c) || c is '@' or '＠' or ':' or '：' or ',' or '，' or '。' or '!' or '！' or '?' or '？';

	internal static void AnalyzeMentions(string msg, string myName, out List<string> mentions, out bool addressedToMe)
	{
		mentions = new List<string>();
		addressedToMe = true;
		if (string.IsNullOrEmpty(msg) || (msg.IndexOf('@') < 0 && msg.IndexOf('＠') < 0)) return;

		var onlineNames = GetOnlinePlayerNames(includeSelf: true);
		onlineNames.Sort((a, b) => b.Length.CompareTo(a.Length));
		var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		for (int i = 0; i < msg.Length; i++)
		{
			if (msg[i] != '@' && msg[i] != '＠') continue;
			if (i > 0 && IsAsciiWordChar(msg[i - 1])) continue;   // 跳过邮箱等非点名
			int start = i + 1;
			if (start >= msg.Length || IsMentionStopChar(msg[start])) continue;

			string hit = null;
			foreach (string alias in AllMentionAliases)
			{
				if (start + alias.Length <= msg.Length
					&& string.Compare(msg, start, alias, 0, alias.Length, StringComparison.OrdinalIgnoreCase) == 0
					&& IsMentionBoundary(msg, start + alias.Length, alias))
				{
					hit = alias;
					break;
				}
			}
			if (hit == null)
			{
				foreach (string nm in onlineNames)
				{
					if (start + nm.Length <= msg.Length
						&& string.Compare(msg, start, nm, 0, nm.Length, StringComparison.OrdinalIgnoreCase) == 0
						&& IsMentionBoundary(msg, start + nm.Length, nm))
					{
						hit = nm;
						break;
					}
				}
			}
			if (hit == null)
			{
				int end = start;
				while (end < msg.Length && !IsMentionStopChar(msg[end])) end++;
				if (end > start) hit = msg.Substring(start, end - start);
			}
			if (!string.IsNullOrEmpty(hit) && seen.Add(hit))
				mentions.Add(hit);
		}

		if (mentions.Count == 0)
		{
			addressedToMe = true;
			return;
		}
		string me = (myName ?? "").Trim();
		foreach (string m in mentions)
		{
			foreach (string alias in AllMentionAliases)
			{
				if (string.Equals(m, alias, StringComparison.OrdinalIgnoreCase))
				{
					addressedToMe = true;
					return;
				}
			}
			if (me.Length > 0 && string.Equals(m, me, StringComparison.OrdinalIgnoreCase))
			{
				addressedToMe = true;
				return;
			}
		}
		addressedToMe = false;
	}

	static string JsonStringArray(List<string> items)
	{
		if (items == null || items.Count == 0) return "[]";
		var sb = new StringBuilder("[");
		for (int i = 0; i < items.Count; i++)
		{
			if (i > 0) sb.Append(',');
			sb.Append('"').Append(HttpServerSystem.JsonEscPublic(items[i])).Append('"');
		}
		sb.Append(']');
		return sb.ToString();
	}

	public override void PostUpdateInput()
	{
		if (Main.dedServ || !ServerConfig.MentionRoutingEnabled || !Main.drawingPlayerChat || string.IsNullOrEmpty(Main.chatText)) return;
		string expanded = ExpandMentions(Main.chatText, InlineMentionRe);
		if (!string.Equals(expanded, Main.chatText, StringComparison.Ordinal))
			Main.chatText = expanded;
	}

	static void OnSendChat(On_ChatHelper.orig_SendChatMessageFromClient orig, ChatMessage message)
	{
		if (ServerConfig.MentionRoutingEnabled && message != null && !string.IsNullOrEmpty(message.Text) && message.Text[0] != '/')
		{
			string expanded = ExpandMentions(message.Text, SendMentionRe);
			if (!string.Equals(expanded, message.Text, StringComparison.Ordinal))
				message = new ChatMessage(expanded);
		}
		orig(message);
	}

	internal static bool HasMeaningfulChatText(string s)
	{
		if (string.IsNullOrEmpty(s)) return false;
		foreach (char c in s)
		{
			if (char.IsLetterOrDigit(c) || c is '?' or '？') return true;
		}
		return false;
	}

	internal static bool TryDecodeChatItemLinks(
		string msg,
		Func<int, string> getItemName,
		Func<int, string> getPrefixName,
		Func<string, string> decodeBase64Item,
		out string decoded,
		out bool drop,
		out bool itemLinkOnly)
	{
		decoded = msg ?? "";
		drop = false;
		itemLinkOnly = false;
		if (string.IsNullOrWhiteSpace(msg))
		{
			drop = true;
			return false;
		}

		bool hasLink = false;
		string stripped = ItemLinkRe.Replace(msg, "");
		decoded = ItemLinkRe.Replace(msg, m =>
		{
			hasLink = true;
			string opts = m.Groups[1].Success ? m.Groups[1].Value : "";
			int.TryParse(m.Groups[2].Value, out int itemId);

			// tML 扩展格式 [i/d<base64>:<id>]：优先用原生 ItemIO 反序列化（带完整模组名/词条/数量）
			if (opts.Length > 1 && (opts[0] == 'd' || opts[0] == 'D') && decodeBase64Item != null)
			{
				try
				{
					string label = decodeBase64Item(opts.Substring(1));
					if (!string.IsNullOrWhiteSpace(label)) return "[" + label + "]";
				}
				catch { /* 失败退回 itemId 查表 */ }
			}

			int prefix = 0;
			int stack = 1;
			if (opts.Length > 0 && opts[0] != 'd' && opts[0] != 'D')
			{
				foreach (string rawPart in opts.Split(',', ';'))
				{
					string part = rawPart.Trim();
					if (part.Length < 2) continue;
					if ((part[0] == 'p' || part[0] == 'P') && int.TryParse(part.Substring(1), out int pVal)) prefix = pVal;
					else if ((part[0] == 's' || part[0] == 'S') && int.TryParse(part.Substring(1), out int sVal)) stack = Math.Max(1, sVal);
				}
			}

			string name = "";
			if (itemId > 0 && getItemName != null)
			{
				try { name = (getItemName(itemId) ?? "").Trim(); } catch { name = ""; }
			}
			if (string.IsNullOrEmpty(name)) name = itemId > 0 ? $"物品#{itemId}" : "物品";

			string prefixName = "";
			if (prefix > 0 && getPrefixName != null)
			{
				try { prefixName = (getPrefixName(prefix) ?? "").Trim(); } catch { prefixName = ""; }
			}
			string full = string.IsNullOrEmpty(prefixName) ? name : $"{prefixName} {name}";
			if (stack > 1) full += $"×{stack}";
			return "[" + full + "]";
		});

		bool hasText = HasMeaningfulChatText(stripped);
		if (!hasLink && !hasText)
		{
			drop = true;
			return false;
		}
		itemLinkOnly = hasLink && !hasText;
		return true;
	}

	static string DecodeBase64ItemLabel(string b64)
	{
		var item = ItemIO.FromBase64(b64);
		if (item == null || item.IsAir) return null;
		string name = item.AffixName();
		if (string.IsNullOrWhiteSpace(name)) name = item.Name;
		if (string.IsNullOrWhiteSpace(name)) return null;
		name = name.Trim();
		return item.stack > 1 ? $"{name}×{item.stack}" : name;
	}

	static string GetPrefixDisplayName(int prefixId)
	{
		if (prefixId <= 0 || prefixId >= Lang.prefix.Length) return "";
		return Lang.prefix[prefixId]?.Value ?? "";
	}

	static void OnDisplay(On_ChatHelper.orig_DisplayMessage orig, NetworkText text, Color color, byte author)
	{
		// 显示跟语音同出(11-19,见 ChatDelay):对话自动念开着时玩家的话先压住,等 overlay 念到再显示;下面的 player_chat 照常马上推
		if (!ChatDelay.TryHold(orig, text, color, author)) orig(text, color, author);
		try
		{
			if (Main.netMode != NetmodeID.MultiplayerClient || author >= Main.maxPlayers || author == Main.myPlayer) return;
			string rawMsg = text?.ToString();
			if (!TryDecodeChatItemLinks(rawMsg, Lang.GetItemNameValue, GetPrefixDisplayName, DecodeBase64ItemLabel, out string msg, out bool drop, out bool itemLinkOnly) || drop)
				return;
			string from = Main.player[author]?.name ?? "";
			string myName = Main.LocalPlayer?.name ?? "";
			bool routing = ServerConfig.MentionRoutingEnabled;
			AnalyzeMentions(msg, myName, out var mentions, out bool addressedToMe);
			EventBus.Emit("player_chat", "{\"from\":\"" + HttpServerSystem.JsonEscPublic(from) + "\",\"who\":" + author
				+ ",\"text\":\"" + HttpServerSystem.JsonEscPublic(msg) + "\""
				+ ",\"mentions\":" + JsonStringArray(mentions)
				+ ",\"addressed_to_me\":" + (addressedToMe ? "true" : "false")
				+ ",\"mention_routing\":" + (routing ? "true" : "false")
				+ ",\"item_link_only\":" + (itemLinkOnly ? "true" : "false") + "}");
			DiagLog.Write($"[chat] <{from}> {msg}" + (itemLinkOnly ? " [纯链接旁听]" : ""));
			if (!itemLinkOnly && (!routing || addressedToMe))
				IdleWatcher.OnChat(from, msg);   // 主播说「待命」「自由活动」(11-24)；纯物品链接或点名路由开启且 @别人 时不误触发自己
		}
		catch (Exception e) { DiagLog.Write("[chat] event failed: " + e.Message); }
	}

	internal static bool Handles(string path) => path is "/chat" or "/chat_voice";

	internal static (int Status, string Body) Dispatch(string path, string payload)
	{
		if (path == "/chat_voice") return ChatVoice.Dispatch(payload);   // 语音开关/地址/谁(11-19)
		string text, say = null;
		bool unmarked = false;
		try
		{
			using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload);
			text = doc.RootElement.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : "";
			// 语音版(11-19):"say":"念的版本";"say":"" 或 "voice":false 这句不念
			if (doc.RootElement.TryGetProperty("say", out var sv) && sv.ValueKind == JsonValueKind.String) say = (sv.GetString() ?? "").Replace('\n', ' ').Replace('\r', ' ').Trim();
			if (doc.RootElement.TryGetProperty("voice", out var vv) && vv.ValueKind == JsonValueKind.False) say = "";
			// 测试用:"unmarked":true 不给服务器报"这句是 /chat 发的",对话记录里会当成窗口里手打的(11-19 测 ChatLog)
			if (doc.RootElement.TryGetProperty("unmarked", out var um) && um.ValueKind == JsonValueKind.True) unmarked = true;
		}
		catch (Exception e) { return Day2Http.Fail("bad_json", 400, e.Message); }
		text = (text ?? "").Replace('\n', ' ').Replace('\r', ' ').Trim().TrimStart('/').Trim();
		if (text.Length == 0) return Day2Http.Fail("bad_params", 400, "POST /chat {\"text\":\"...\"}");
		if (text.Length > MaxLen) text = text.Substring(0, MaxLen);

		long now = EventBus.NowMs();
		lock (_sent)
		{
			while (_sent.Count > 0 && now - _sent.Peek() > WindowMs) _sent.Dequeue();
			long wait = Math.Max(_lastMs + MinGapMs - now, _sent.Count >= MaxInWindow ? _sent.Peek() + WindowMs - now : 0);
			// 【限流了排队,不吞掉】(11-16 联机第三天 P2:给鱼的坐标更正被 429 吞了,她按错的位置开工)。
			// 排队最多 MaxPending 句,到点按顺序自动发(PostUpdateEverything);排满了才回 429
			if (wait > 0 || _pending.Count > 0)
			{
				if (_pending.Count >= MaxPending) return Day2Http.Fail("too_soon", 429, new { retry_after_ms = wait, pending = _pending.Count, rule = $"两句至少隔 {MinGapMs / 1000} 秒,两分钟最多 {MaxInWindow} 句,排队最多 {MaxPending} 句" });
				_pending.Enqueue((text, say));
				DiagLog.Write($"[chat] 限流,排队第 {_pending.Count} 句({wait}ms 后起发): {text}");
				return Day2Http.Ok(new { ok = true, queued = true, position = _pending.Count, send_in_ms = Math.Max(0, wait) + (_pending.Count - 1) * MinGapMs, text });
			}
		}

		string sendText = text;
		string pname = "";
		bool mp = false;
		bool ok = HttpServerSystem.OnMain(() =>
		{
			var p = Main.LocalPlayer;
			if (Main.gameMenu || p == null || !p.active) return "no_player";
			pname = p.name;
			mp = Main.netMode == NetmodeID.MultiplayerClient;
			if (mp) { if (!unmarked) ChatLog.MarkAgent(sendText); ChatHelper.SendChatMessageFromClient(new ChatMessage(sendText)); }
			else Main.NewText($"<{p.name}> {sendText}");
			return "";
		}, out string err, timeoutMs: 2500);
		if (!ok) return Day2Http.Fail("game_busy", 503);
		if (err != "") return Day2Http.Fail(err, 409);

		lock (_sent) { _sent.Enqueue(now); _lastMs = now; }
		// 语音:发话方顺手 POST overlay /say(线程池上发,不等;voice=claude/deepseek 表示发了,off_*/skipped 表示没念)
		string voice = ChatVoice.Speak(sendText, say, pname, mp);
		DiagLog.Write($"[chat] sent(语音 {voice}): {sendText}");
		return Day2Http.Ok(new { ok = true, text = sendText, multiplayer = mp, voice });
	}
}

public class AtMentionCommand : ModCommand
{
	public override string Command => "at";
	public override CommandType Type => CommandType.Chat;
	public override string Description { get; } = "查看当前 @编号 与角色名对照表（输入 @1/@2 会自动展开）";

	public override void Action(CommandCaller caller, string input, string[] args)
	{
		if (Main.netMode != NetmodeID.MultiplayerClient)
		{
			caller.Reply("当前为单人模式，无联机队友。");
			return;
		}
		var map = TeamChat.GetMentionMap(forceRefresh: true);
		if (map.Count == 0)
		{
			caller.Reply("当前房间内暂无其他在线玩家。");
			return;
		}
		var keys = new List<int>(map.Keys);
		keys.Sort();
		var parts = new List<string>();
		foreach (int k in keys) parts.Add($"@{k}=@{map[k]}");
		string state = ServerConfig.MentionRoutingEnabled
			? "（服务端 @点名路由：已开启）"
			: "（服务端 @点名路由：未开启，可在 模组配置 → Ai terra 联机设置（服务端） 中开启）";
		caller.Reply("当前在线 @编号 快捷点名：" + string.Join("  ", parts) + " " + state);
	}
}
