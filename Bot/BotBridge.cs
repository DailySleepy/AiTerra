using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using Terraria;
using Terraria.ModLoader;

// 原 TerrariaBotMod(作者 NekoNja&鱼在试),11-12 合并进 Ai terra(当时内部名 TerraBlind,11-29 改为 AiTerra)。
// 原来两个 mod 互不引用、靠反射找对方的类,合并后都改成直接调用。
namespace AiTerra.Bot
{    /// <summary>
    /// TCP 桥接：127.0.0.1:7777。
    /// 外部 Python 负责决策；模组只做两件事：导出状态、应用输入/指令。
    /// 断连 2 秒自动松开所有按键（安全底线）：方向键/跳/使用只认 input 指令，2 秒没有新的 input 就不再写。
    /// </summary>
    public class BotBridge : ModSystem
    {
        // 旧的 TerrariaBotMod 也开着就整块让给它:两边都开 7777 会抢端口,憋气反射也会跑两份
        public static bool Enabled => !ModLoader.HasMod("TerrariaBotMod");

        // 专用服务器上没有本地玩家,桥没用,还会在服务器开 7777 之前把端口占掉
        public override bool IsLoadingEnabled(Mod mod) => Enabled && !Main.dedServ;

        // 默认 7777。同机开两个客户端联机时,两个都要开这个桥,Terraria 服务器默认也用 7777:
        // 给每个进程设环境变量 AITERRA_BOT_PORT(旧名 TERRABLIND_BOT_PORT 也认)(和 HTTP 端口的 TERRABLIND_HTTP_PORT 一样的用法)
        public static readonly int Port =
            int.TryParse(EnvVar.Get("BOT_PORT"), out int p) && p > 1024 && p < 65536 ? p : 7777;

        // 12-16 安全修复:这个 TCP 桥默认不开。以前模组一加载就监听 7777(主菜单也开),
        // 装了模组的单机玩家都暴露着,而仓库里已经没有客户端在用它(AI 都走 HTTP 17878)。
        // 要用原 TerrariaBotMod 的 Python 客户端,设环境变量 AITERRA_BOT_PORT(端口号)才开。
        public static readonly bool Listen = !string.IsNullOrWhiteSpace(EnvVar.Get("BOT_PORT"));

        public static readonly ConcurrentQueue<string> Outbox = new ConcurrentQueue<string>();
        public static long LastRecvTicks;
        private const int MaxQueued = 20;          // 最多攒 1 秒的 state
        private const int MaxCommands = 256;
        private const int MaxLineBytes = 64 * 1024;
        private static readonly UTF8Encoding StrictUtf8 = new(false, true);
        private static volatile bool _hasClient;

        private static TcpListener _listener;
        private static volatile TcpClient _client;
        private static Thread _thread;
        private static volatile bool _running;
        private static Mod _mod;

        public override void Load()
        {
            _mod = Mod;
            if (!Listen)
            {
                Mod.Logger.Info("[BotBridge] 没设 AITERRA_BOT_PORT,TCP 桥不开");
                return;
            }
            _running = true;
            _thread = new Thread(ServerLoop) { IsBackground = true, Name = "TerrariaBotBridge" };
            _thread.Start();
        }

        // 核对 BotPlayer 排在最后(SetControls 以它为准)
        public override void PostSetupContent()
        {
            var names = new List<string>();
            foreach (var mp in ModContent.GetContent<ModPlayer>())
                if (mp.Mod == Mod) names.Add(mp.Name);
            Mod.Logger.Info("[bot] ModPlayer 顺序: " + string.Join(", ", names));
        }

        public override void Unload()
        {
            _running = false;
            try { _client?.Close(); } catch { }
            try { _listener?.Stop(); } catch { }
            _thread = null;
            _mod = null;
        }

        private static void ServerLoop()
        {
            try
            {
                _listener = new TcpListener(IPAddress.Loopback, Port);
                _listener.Start();
                _mod.Logger.Info("[BotBridge] listening on 127.0.0.1:" + Port);

                while (_running)
                {
                    TcpClient client;
                    try
                    {
                        client = _listener.AcceptTcpClient();
                    }
                    catch (Exception)
                    {
                        break;
                    }

                    _client = client;
                    try
                    {
                        ServeClient(client);
                    }
                    catch (Exception)
                    {
                        // 客户端断开 / 写失败，回到 accept 等待新连接
                    }
                    finally
                    {
                        _hasClient = false;
                        _client = null;
                        try { client.Close(); } catch { }
                        _mod?.Logger.Info("[BotBridge] client disconnected");
                    }
                }
            }
            catch (Exception e)
            {
                _mod?.Logger.Error("[BotBridge] " + e);
            }
        }

        // 只有接收线程往队尾加，游戏线程从队首取。拒绝连接时只撤掉它自己的待执行指令，
        // 不能清空整个队列：上一个客户端可能刚发完命令就正常断开了。
        internal static class Inbox
        {
            private static readonly LinkedList<(TcpClient Source, string Line)> Pending = new();

            public static bool TryDequeue(out string line)
            {
                lock (Pending)
                {
                    line = Pending.First?.Value.Line;
                    if (line == null) return false;
                    Pending.RemoveFirst();
                    return true;
                }
            }

            public static bool AddBatch(TcpClient client, List<string> lines)
            {
                lock (Pending)
                {
                    foreach (string line in lines)
                    {
                        if (Pending.Count >= MaxCommands) return false;
                        Pending.AddLast((client, line));
                    }
                    return true;
                }
            }

            public static void Discard(TcpClient client)
            {
                lock (Pending)
                    while (Pending.Last?.Value.Source == client) Pending.RemoveLast();
            }
        }

        // 每行都必须是 BotPlayer.HandleCommand 认识的 JSON 对象。HTTP 请求行和所有请求头
        // 都过不了这道检查，不能像以前那样忽略坏行、继续把正文里的 JSON 当命令。
        private static string ParseCommand(ReadOnlySpan<byte> bytes, bool first)
        {
            try
            {
                string line = StrictUtf8.GetString(bytes).Trim();
                if (first && (line.Contains(" HTTP/1.", StringComparison.OrdinalIgnoreCase)
                    || line.Contains(" HTTP/2", StringComparison.OrdinalIgnoreCase))) return null;
                using var doc = JsonDocument.Parse(line);
                if (!doc.RootElement.TryGetProperty("cmd", out var cmd) || cmd.ValueKind != JsonValueKind.String)
                    return null;
                return cmd.GetString() is "input" or "select" or "inv" or "craft" or "heal" or "oxygen_diag"
                    or "favorite" or "mine" or "place" or "trash" ? line : null;
            }
            catch (Exception e) when (e is JsonException or DecoderFallbackException or InvalidOperationException)
            {
                return null;
            }
        }

        private static void ServeClient(TcpClient client)
        {
            client.NoDelay = true;
            client.SendTimeout = 2000;   // 对方不读 state 时，写也不能一直占着唯一的连接
            var stream = client.GetStream();
            _mod?.Logger.Info("[BotBridge] client connected");
            while (Outbox.TryDequeue(out _)) { }
            _hasClient = true;

            // 按字节攒到换行再解码，避免把跨两次读取的中文拆坏。多留一字节给换行符。
            var buf = new byte[MaxLineBytes + 1];
            int used = 0;
            var batch = new List<string>();
            bool first = true, inObject = false, warnedFull = false;

            void Reject(string reason)
            {
                Inbox.Discard(client);
                _mod?.Logger.Warn($"[BotBridge] {reason}，丢弃本连接的待执行指令并断开");
            }

            while (_running)
            {
                // 不设"多久没发命令就踢":浏览器一连上就发请求行,第一个字节就会被下面拒掉;
                // 只收 state 不发命令的正常客户端也不该被踢。
                // 先读后写：有的客户端发完命令就断开。Poll 也能发现没有剩余数据的正常断连。
                if (client.Client.Poll(4000, SelectMode.SelectRead))
                {
                    int n = stream.Read(buf, used, buf.Length - used);
                    if (n == 0) return;
                    int end = used + n, start = 0;
                    bool overflow = false;
                    for (int i = used; i < end; i++)
                    {
                        // 首个非空白字节就能排除 HTTP，不用等请求头发完。
                        if (!inObject)
                        {
                            if (buf[i] is (byte)' ' or (byte)'\t' or (byte)'\r') continue;
                            if (buf[i] != '{') { Reject("收到 HTTP 或非 JSON 对象"); return; }
                            inObject = true;
                        }
                        if (buf[i] != '\n') continue;
                        string line = ParseCommand(buf.AsSpan(start, i - start), first);
                        if (line == null)
                        {
                            Reject("收到非法指令");
                            return;
                        }
                        first = inObject = false;
                        if (batch.Count < MaxCommands) batch.Add(line);
                        else overflow = true;
                        start = i + 1;
                    }
                    used = end - start;
                    if (used > MaxLineBytes)
                    {
                        Reject("单行超过 64 KiB");
                        return;
                    }
                    if (start > 0)
                    {
                        if (used > 0) Buffer.BlockCopy(buf, start, buf, 0, used);
                        // 这次读到的整批行都检查完再交给游戏线程。连续溢出只记一次。
                        bool full = !Inbox.AddBatch(client, batch) || overflow;
                        batch.Clear();
                        if (full && !warnedFull) _mod?.Logger.Warn("[BotBridge] 指令队列已满，丢弃新指令");
                        warnedFull = full;
                        LastRecvTicks = Environment.TickCount64;
                    }
                }

                if (Outbox.TryDequeue(out var msg))
                {
                    var bytes = Encoding.UTF8.GetBytes(msg + "\n");
                    stream.Write(bytes, 0, bytes.Length);
                }
            }
        }

        public static void Send(string json)
        {
            // 没人连着就不攒。以前一直攒、不设上限，连上时先灌过去十几分钟的旧 state（实测 97MB），
            // 写完才读命令，发完就断的客户端命令全丢
            if (!_hasClient) return;
            Outbox.Enqueue(json);
            while (Outbox.Count > MaxQueued && Outbox.TryDequeue(out _)) { }
        }
    }
}
