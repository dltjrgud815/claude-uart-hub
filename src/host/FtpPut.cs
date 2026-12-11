// FTP 올리기 하나 — `uart fw` 의 LAN 경로(보드의 busybox ftpd: -A 익명·-w 쓰기·inbox 로 chroot, 포트 LanPlan.FtpPort).
//   필요한 명령만 쓴다: USER(·PASS) → TYPE I → PASV → STOR → 226. 데이터 연결은 PASV 응답의 주소 대신 제어 연결과 같은 주소로 붙는다.
//   보내면서 원본 md5 를 다시 잰다(보내는 중 원본이 바뀌었는지 — 부르는 쪽이 보드 md5 와 함께 대조).
using System;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace UartHub
{
    public static class FtpPut
    {
        static readonly Regex Pasv = new Regex(@"(\d{1,3}),(\d{1,3}),(\d{1,3}),(\d{1,3}),(\d{1,3}),(\d{1,3})", RegexOptions.CultureInvariant);

        /// <summary>227 응답에서 데이터 포트(p1*256+p2). 못 읽으면 -1.</summary>
        public static int PasvPort(string reply)
        {
            var m = Pasv.Match(reply ?? "");
            if (!m.Success) return -1;
            int p1 = int.Parse(m.Groups[5].Value), p2 = int.Parse(m.Groups[6].Value);
            if (p1 > 255 || p2 > 255) return -1;
            int p = p1 * 256 + p2;
            return p > 0 ? p : -1;
        }

        /// <summary>응답 줄의 세 자리 코드. 아니면 -1.</summary>
        public static int Code(string line)
            => line != null && line.Length >= 3 && line.Take(3).All(char.IsDigit) ? int.Parse(line.Substring(0, 3)) : -1;

        /// <summary>여러 줄 응답("123-…" … "123 …")이면 끝 줄까지 읽어 그 끝 줄을 돌려준다.</summary>
        public static string ReadReply(Func<string> readLine)
        {
            string first = readLine() ?? throw new IOException("FTP: connection closed");
            if (first.Length < 4 || first[3] != '-') return first;
            string code = first.Substring(0, 3), l;
            while ((l = readLine()) != null)
                if (l.Length >= 4 && l.StartsWith(code, StringComparison.Ordinal) && l[3] == ' ') return l;
            throw new IOException("FTP: connection closed in a multi-line reply");
        }

        /// <summary>host:port 에 연결. src = PC 어댑터 주소(lan.pc_iface.ip — 그 어댑터로 나감), null 이면 경로표대로.</summary>
        public static TcpClient Connect(string host, int port, int ms, string src = null)
        {
            TcpClient t;
            try { t = PcNet.Tcp(src); }
            catch (Exception e) when (e is SocketException || e is FormatException) { throw new IOException("FTP: bind " + src + " failed: " + e.Message); }
            try
            {
                if (!t.ConnectAsync(host, port).Wait(ms)) throw new IOException("FTP: connect timeout " + host + ":" + port);
                return t;
            }
            catch (AggregateException e) { t.Dispose(); throw new IOException("FTP: connect " + host + ":" + port + " failed: " + (e.InnerException?.Message ?? e.Message)); }
            catch { t.Dispose(); throw; }
        }

        /// <summary>local 을 remote(서버 루트 기준 이름)로 올린다. 보낸 바이트의 md5(소문자). pct = 25·50·75·100 진행 알림.
        /// src = PC 어댑터 주소(제어·데이터 연결 모두 그 주소로 바인딩), null 이면 경로표대로.</summary>
        public static string Upload(string host, string local, string remote, long size, Action<int> pct, string src = null)
        {
            using var ctl = Connect(host, LanPlan.FtpPort, 5000, src);
            ctl.ReceiveTimeout = 30000; ctl.SendTimeout = 30000;
            var ns = ctl.GetStream();
            using var rd = new StreamReader(ns, Encoding.ASCII, false, 1024, leaveOpen: true);
            void Send(string cmd) { var b = Encoding.ASCII.GetBytes(cmd + "\r\n"); ns.Write(b, 0, b.Length); }
            string Expect(string cmd, params int[] ok)
            {
                if (cmd != null) Send(cmd);
                string l = ReadReply(rd.ReadLine);
                if (!ok.Contains(Code(l))) throw new IOException("FTP " + (cmd ?? "greeting").Split(' ')[0] + ": " + l);
                return l;
            }
            Expect(null, 220);
            if (Code(Expect("USER " + LanPlan.FtpUser, 230, 331)) == 331) Expect("PASS " + LanPlan.FtpPass, 230);
            Expect("TYPE I", 200);
            int dp = PasvPort(Expect("PASV", 227));
            if (dp < 0) throw new IOException("FTP PASV: no port in the reply");
            using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
            using (var data = Connect(host, dp, 5000, src))
            {
                data.SendTimeout = 60000;
                Expect("STOR " + remote, 125, 150);
                var ds = data.GetStream();
                using (var i = new FileStream(local, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan))
                {
                    var buf = new byte[1 << 20];
                    long done = 0;
                    int next = 25, n;
                    while ((n = i.Read(buf, 0, buf.Length)) > 0)
                    {
                        ds.Write(buf, 0, n);
                        md5.AppendData(buf, 0, n);
                        done += n;
                        if (size > 0 && done * 100 / size >= next) { pct?.Invoke(next); next += 25; }
                    }
                }
                ds.Flush();
                data.Client.Shutdown(SocketShutdown.Send);
            }
            ctl.ReceiveTimeout = 120000;                                            // 보드가 SD 에 다 쓴 뒤 226
            Expect(null, 226, 250);
            try { Send("QUIT"); } catch (Exception) { }
            return Convert.ToHexString(md5.GetHashAndReset()).ToLowerInvariant();
        }
    }
}
