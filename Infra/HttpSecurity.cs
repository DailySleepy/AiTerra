using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using Terraria;

namespace AiTerra
{
	// 【本机 HTTP 接口的安全闸】(12-16 观众私信报告两个问题,这里一起堵)
	//
	// 1. 跨站请求:以前所有回包都带 Access-Control-Allow-Origin: *,而且不看来源。玩家开着游戏时,
	//    浏览器里随便哪个网页(包括广告里的脚本)都能 fetch 127.0.0.1:17878 读状态、发指令、连 /ws。
	//    就算去掉 CORS 头,"简单请求"(text/plain 的 POST、<img> 的 GET)照样能打到接口上执行,只是读不到回包,
	//    所以光改头不够,要在派发前按来源拒掉。
	//    规则:
	//    - Host 头必须是回环名字(127.0.0.1 / localhost / [::1]),挡 DNS rebinding;
	//    - 带 Origin 的(浏览器发的)只认回环源(http://127.0.0.1:任意端口、http://localhost:任意端口),
	//      另外可以用环境变量 AITERRA_HTTP_ALLOW_ORIGINS 加白名单(逗号分隔,写完整的 scheme://host:port);
	//      Origin 是 "null"(沙盒 iframe、file:// 页面)一律不认,沙盒 iframe 谁都能造;
	//    - 不带 Origin 的:脚本/插件/curl 不带 Origin,放行;浏览器的 <img>/导航这类 GET 也不带 Origin,
	//      靠 Sec-Fetch-Site 区分,cross-site 拒掉(same-site 在 127.0.0.1 上意味着发起页也在本机回环上)。
	//    - CORS 回包只回显认可的那个源,不再是 *。
	//
	// 2. 文件路径:/region_*、/design_* 的 "file" 以前给绝对路径就直接用,相对路径带 .. 也能逃出去,
	//    配合 1 就是任意网页能改写本机文件。现在一律限制在 <存档目录>/AiTerra/ 下面,
	//    要用别的目录的设计稿/区域文件,设环境变量 AITERRA_FILE_ROOTS(分号分隔的目录)。
	internal static class HttpSecurity
	{
		// ───────────── 1. 请求来源 ─────────────
		static readonly string[] LoopbackHosts = { "127.0.0.1", "localhost", "::1", "[::1]" };

		static HashSet<string> _extraOrigins;
		static HashSet<string> ExtraOrigins => _extraOrigins ??= new HashSet<string>(
			(EnvVar.Get("HTTP_ALLOW_ORIGINS") ?? "")
				.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries)
				.Select(s => s.Trim().TrimEnd('/')),
			StringComparer.OrdinalIgnoreCase);

		static bool IsLoopbackName(string host)
		{
			if (string.IsNullOrEmpty(host)) return false;
			foreach (string h in LoopbackHosts)
				if (string.Equals(host, h, StringComparison.OrdinalIgnoreCase)) return true;
			return false;
		}

		// Host 头去掉端口("127.0.0.1:17878"、"[::1]:17878"、"localhost")
		static string HostOnly(string hostHeader)
		{
			if (string.IsNullOrEmpty(hostHeader)) return "";
			string h = hostHeader.Trim();
			if (h.StartsWith("["))
			{
				int close = h.IndexOf(']');
				return close > 0 ? h.Substring(0, close + 1) : h;
			}
			int colon = h.LastIndexOf(':');
			return colon >= 0 ? h.Substring(0, colon) : h;
		}

		static bool IsAllowedOrigin(string origin)
		{
			if (ExtraOrigins.Contains(origin.TrimEnd('/'))) return true;
			if (!Uri.TryCreate(origin, UriKind.Absolute, out var u)) return false;
			if (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps) return false;
			return IsLoopbackName(u.Host);
		}

		/// <summary>
		/// 派发前调用。返回 null 表示放行(allowOrigin 是要回显的 CORS 源,可能为 null);
		/// 否则是拒绝原因,调用方回 403。
		/// </summary>
		public static string Check(HttpListenerRequest req, out string allowOrigin)
		{
			allowOrigin = null;
			if (!IsLoopbackName(HostOnly(req.Headers["Host"]))) return "bad_host";

			string origin = req.Headers["Origin"];
			if (!string.IsNullOrEmpty(origin))
			{
				if (!IsAllowedOrigin(origin)) return "bad_origin";
				allowOrigin = origin;
				return null;
			}
			// 没有 Origin:非浏览器客户端,或浏览器的 no-cors GET(<img>、<script>、地址栏)
			string site = req.Headers["Sec-Fetch-Site"];
			if (string.Equals(site, "cross-site", StringComparison.OrdinalIgnoreCase)) return "cross_site";
			return null;
		}

		/// <summary>拒绝时回 403,不派发、不升级 WebSocket。</summary>
		public static void Reject(HttpListenerContext ctx, string why)
		{
			try
			{
				var res = ctx.Response;
				byte[] body = System.Text.Encoding.UTF8.GetBytes(
					"{\"ok\":false,\"error\":\"forbidden_origin\",\"why\":\"" + why +
					"\",\"hint\":\"AiTerra 只接受本机程序和本机回环网页的请求;别的网页要用,设环境变量 AITERRA_HTTP_ALLOW_ORIGINS\"}");
				res.StatusCode = 403;
				res.ContentType = "application/json";
				res.ContentLength64 = body.Length;
				res.OutputStream.Write(body, 0, body.Length);
				res.OutputStream.Close();
			}
			catch { try { ctx.Response.Abort(); } catch { } }
		}

		// ───────────── 2. 文件路径 ─────────────
		public static string Root => Path.GetFullPath(Path.Combine(Main.SavePath, "AiTerra"));

		static IEnumerable<string> AllowedRoots()
		{
			yield return Root;
			foreach (string r in (EnvVar.Get("FILE_ROOTS") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
			{
				string full;
				try { full = Path.GetFullPath(r.Trim()); } catch { continue; }
				yield return full;
			}
		}

		static bool IsUnder(string full, string root)
		{
			var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
			string r = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
			return full.StartsWith(r, cmp);
		}

		/// <summary>
		/// 请求里给的文件名 → 实际路径。相对路径相对 <存档目录>/AiTerra/&lt;subDir&gt;/;
		/// 结果(含 .. 展开后)必须落在 <存档目录>/AiTerra/ 或 AITERRA_FILE_ROOTS 里的某个目录下面,否则返回 null、error 写原因。
		/// </summary>
		public static string ResolveFile(string subDir, string name, out string error)
		{
			error = null;
			name = (name ?? "").Trim();
			if (name == "") { error = "bad_file: 要给 file"; return null; }
			string full;
			try
			{
				string baseDir = Path.Combine(Root, subDir);
				full = Path.GetFullPath(Path.IsPathRooted(name) ? name : Path.Combine(baseDir, name));
			}
			catch (Exception e) { error = "bad_file: " + e.Message; return null; }

			foreach (string root in AllowedRoots())
				if (IsUnder(full, root)) return full;

			error = $"file_outside_root: 文件只能放在 {Path.Combine(Root, subDir)} 下面(用相对路径);" +
				"别的目录要用,设环境变量 AITERRA_FILE_ROOTS=目录1;目录2 后重开游戏";
			return null;
		}
	}
}
