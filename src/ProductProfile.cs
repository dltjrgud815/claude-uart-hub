// 제품 프로필: 보드·펌웨어마다 다른 "기본값"(로더 표시·부팅 경계·U-Boot 프롬프트·앱 오류 패턴·앱 오류 코드 이름)을 코드 밖 파일로 둔다.
//
//   찾는 순서: 환경변수 UART_HUB_PROFILE(파일 경로 — 빈 값이면 프로필 없음, 개발·시험용)
//            → exe 옆 UartHub.profile.json → 없으면 일반 Linux 기본값(Generic).
//   우선순위: 일반 기본값 < 프로필 < config.json(같은 키를 주면 config 가 이긴다). events.patterns 의 off 는 프로필 패턴에도 쓸 수 있다.
//   깨진 프로필: 일반 기본값으로 돌고 Error 에 이유를 남긴다(hub status --json 의 profile.error, hub.log).
//
// 파일 형식(JSONC — 주석·끝 쉼표 허용):
//   {
//     "name": "evb-a",                                   // 표시용
//     "loader_marker_re": "LDR>T",                       // 로더 표시(줄 어디에 있든 실제 리셋). 빈 문자열 = 없음
//     "boot_re": "reboot: Restarting system|LDR>T|^\\[\\s+0\\.0\\d+\\]",
//     "uboot_prompt_re": "^evb: ",
//     "event_patterns": { "app_error": ["APPFAULT\\((?!(?i:BA\\)\\(000f\\)))"] },   // 종류마다 일반 기본 패턴에 더한다
//     "app_codes": [ { "re": "APPFAULT\\([^)\\s]*\\)" }, { "re": "(?i)app_wdt", "code": "WDT" } ], // 앱 오류 txt 이름의 코드
//     "usb_update": [ { "board_re": "^evb-a$", … } ],      // `uart fw` 규칙(보드마다, 아래 UsbUpdateRule)
//     "fw_nand": [ { "board_re": "^evb-a$", … } ]          // `uart fw <포트> <빌드 폴더>` — 파티션 이미지 여러 개를 보드 updater 로 굽기(아래 FwNandRule)
//   }
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace UartHub
{
    public sealed class ProductProfile
    {
        public const string FileName = "UartHub.profile.json";
        public const string EnvVar = "UART_HUB_PROFILE";
        public const string GenericBootRe = @"reboot: Restarting system|^\[\s+0\.0\d+\]";
        public const string GenericUbootPromptRe = "^=> ";

        /// <summary>앱 오류 코드 규칙: Re 가 맞으면 Code(없으면 맞은 글자 그대로).</summary>
        public sealed class AppCodeRule
        {
            public string Text;
            public Regex Re;
            public string Code;
        }

        /// <summary>
        /// `uart fw`(펌웨어 넣기) 규칙 하나 — 보드 이름(board_re)이 맞는 케이블에 쓴다. 경로(LAN·USB)와 상관없이 필요한 것.
        ///   cfg                 이 보드에 맞는 빌드 구성 이름. 펌웨어 파일과 같은 폴더에서 cfg_file_re 에 맞는 파일 이름의 첫 묶음(그룹 1)이 이것과 같아야 굽는다
        ///                       (다른 구성의 FW 는 부팅이 멈출 수 있다) · cfg_file_re = 빌드가 남기는 구성 표시 파일 이름(그룹 1 = 구성 이름)
        ///   dest_dir            받은 파일을 놓을 곳(업데이트 트리거 위치) · file_re = 올릴 수 있는 파일 이름
        ///   version_cmd         앞뒤 버전 비교 · boot_marker_re = 업데이트 재부팅을 세는 줄(비면 loader_marker_re) · update_timeout_s
        /// </summary>
        public sealed class FwRule
        {
            public string BoardRe, Cfg, CfgFileRe, DestDir, FileRe;
            public string VersionCmd = "cat /proc/version";
            public string BootMarkerRe = "";
            public int UpdateTimeoutS = 420;
            public Regex Board, File, CfgFile;
        }

        /// <summary>
        /// USB 케이블 경로(LAN 이 없을 때)의 보드 명령 — 보드 이름(board_re)이 맞는 케이블에 쓴다.
        ///   intercept_after_re  재부팅 뒤 이 줄이 보이면 intercept 를 바로(프롬프트를 기다리지 않고) 보낸다 — 부팅 중 USB 포트를 장치 모드로 남겨 두는 한 줄
        ///   intercept_check     프롬프트가 뜬 뒤 실행해 rc 0 이면 가로채기 성공(아니면 다시 재부팅, intercept_tries 번까지)
        ///   gadget_on / off     USB 저장장치 켜기({image} = 내줄 이미지 파일, {serial} = 이 케이블 전용 시리얼 — PC 가 이 값으로 드라이브를 찾는다) / 끄기
        ///   stage_dir           보드 쪽 작업 폴더(이미지·받은 파일. 끝나면 지운다 — fw.dest_dir 와 같거나 그 위면 안 됨)
        /// </summary>
        public sealed class UsbUpdateRule
        {
            public string BoardRe, InterceptAfterRe, Intercept, InterceptCheck, GadgetOn, GadgetOff, StageDir;
            public int InterceptTries = 3;
            public Regex Board;
        }

        /// <summary>
        /// USB-LAN 직결 통로 규칙 하나(`/connect-board COMx`, LanManager) — 보드 이름(board_re)이 맞는 케이블에 쓴다.
        ///   power_on / power_off   보드 USB 포트 5V 켜기 / 끄기(power_off 없으면 ':' — 끄지 않음)
        ///   ext_vbus_check         5V 를 끈 상태에서 실행해 rc 0 이면 외부 5V 없음(켜도 안전). PC USB 케이블이 꽂혀 있으면 rc ≠ 0 이어야 한다
        ///   iface · inbox          네트워크 인터페이스 이름 · FTP 가 쓰는 폴더(그 안으로 chroot)
        ///   min_uptime_s           부팅 뒤 이 시간이 지나야 올린다(앱 초기화 구간을 피함)
        /// </summary>
        public sealed class UsbLanRule
        {
            public string BoardRe, PowerOn, PowerOff = ":", ExtVbusCheck = "true", Iface = "eth0", Inbox;
            public int MinUptimeS = 25;
            public Regex Board;
        }

        /// <summary>
        /// `uart fw <포트> <빌드 폴더|그 안의 파일>` 규칙 하나(빌드 결과의 파티션 이미지 여러 개를 보드 updater 로 굽기) — 보드 이름(board_re)이 맞는 케이블에 쓴다.
        ///   cfg · cfg_file_re   FwRule 과 같음(빌드 폴더에서 구성 이름을 읽어 대조)
        ///   files               폴더를 주면 올리는 파일 이름(빌드 폴더 바로 아래) · parts = --parts 이름 → 파일 이름
        ///   single_modes        파일 하나만 넣을 때 그 파일 → updater 인자(있으면 그 모드, 없으면 다중 모드) · multi_needs_any = 다중 모드면 이 중 하나는 있어야 함
        ///   loader_file         --loader 일 때만 더하는 파일(빌드 폴더 기준 상대 경로, 보드에는 이름만)
        ///   never_files · never_re   올리지 않고, dest_dir 에 있으면 시작하지 않는 이름(다음 부팅이나 updater 가 다르게 동작하는 트리거)
        ///   dest_dir            updater 가 읽는 폴더 · tools_check · idle_check = 보드 점검 명령(rc 0 이어야 시작)
        ///   write_prepare · write_check · write_cmd · dry_run_args · done_re · fail_re · write_timeout_s   쓰기(보드 스크립트가 write_cmd 를 백그라운드로 띄우고 로그를
        ///                       grep -E 로 본다 — done_re·fail_re 는 POSIX ERE 로도 같은 뜻이어야 함) · write_restore = dry-run 뒤 write_prepare 되돌리기
        ///   dry_run_args        --dry-run 에 붙이는 updater 인자(없으면 --dry-run 을 거절 — 빠지면 실제로 쓴다) · dry_run_check = 보드 updater 가 그 인자를 아는지(rc 0)
        ///   recovery_off        dry-run 이 실패로 끝났을 때 updater 가 켜 둔 복구 표시를 끄는 명령(있으면)
        ///   SD(FAT)는 이름의 대소문자를 가리지 않으므로 dest_dir 에 남은 이름은 대소문자 무시로 비교한다
        ///   reboot_cmd · version_cmd · boot_marker_re · update_timeout_s   쓴 뒤 재부팅·버전 확인
        /// </summary>
        public sealed class FwNandRule
        {
            public string BoardRe, Cfg, CfgFileRe, LoaderFile, DestDir, WritePrepare, WriteCheck, WriteRestore, WriteCmd, DryRunArgs, DryRunCheck, RecoveryOff, DoneRe, FailRe, NeverRe;
            public string ToolsCheck = "true", IdleCheck = "true", RebootCmd = "sync;reboot -f", VersionCmd = "cat /proc/version", BootMarkerRe = "";
            public IReadOnlyList<string> Files = Array.Empty<string>(), NeverFiles = Array.Empty<string>(), MultiNeedsAny = Array.Empty<string>();
            public IReadOnlyDictionary<string, string> Parts = new Dictionary<string, string>(), SingleModes = new Dictionary<string, string>();
            public int WriteTimeoutS = 300, UpdateTimeoutS = 240;
            public Regex Board, CfgFile, Done, Fail, Never;
            /// <summary>loader_file 의 파일 이름(보드에 놓는 이름). 없으면 null.</summary>
            public string LoaderName => LoaderFile == null ? null : LoaderFile.Substring(LoaderFile.LastIndexOf('/') + 1);
            /// <summary>dest_dir 에 있으면 시작하지 않는 이름인가(never_files·never_re, 대소문자 무시 — FAT).</summary>
            public bool IsNever(string name)
            {
                if (NeverFiles.Contains(name, StringComparer.OrdinalIgnoreCase)) return true;
                try { return Never != null && Never.IsMatch(name); } catch (RegexMatchTimeoutException) { return true; }
            }
            /// <summary>올리는 이미지 이름(files·로더)인가(대소문자 무시 — FAT).</summary>
            public bool IsImage(string name) => Files.Contains(name, StringComparer.OrdinalIgnoreCase) || (LoaderName != null && string.Equals(name, LoaderName, StringComparison.OrdinalIgnoreCase));
        }

        public string Name { get; private set; }
        /// <summary>읽은 파일(프로필이 없으면 null).</summary>
        public string Path { get; private set; }
        /// <summary>읽기·검증 실패 이유(있으면 이 프로필은 일반 기본값으로 동작).</summary>
        public string Error { get; private set; }
        public string LoaderMarkerRe { get; private set; } = "";
        public string BootRe { get; private set; } = GenericBootRe;
        public string UbootPromptRe { get; private set; } = GenericUbootPromptRe;
        public IReadOnlyDictionary<string, string[]> EventDefaults { get; private set; } = EventKinds.GenericDefaults;
        public IReadOnlyList<AppCodeRule> AppCodes { get; private set; } = Array.Empty<AppCodeRule>();
        public IReadOnlyList<UsbUpdateRule> UsbUpdate { get; private set; } = Array.Empty<UsbUpdateRule>();
        public IReadOnlyList<FwRule> Fw { get; private set; } = Array.Empty<FwRule>();
        public IReadOnlyList<FwNandRule> FwNand { get; private set; } = Array.Empty<FwNandRule>();

        /// <summary>이 보드의 fw_nand 규칙(순서대로 처음 맞은 것). 없으면 null.</summary>
        public FwNandRule FwNandFor(string board)
        {
            if (string.IsNullOrEmpty(board)) return null;
            foreach (var r in FwNand)
            {
                try { if (r.Board.IsMatch(board)) return r; }
                catch (RegexMatchTimeoutException) { }
            }
            return null;
        }

        /// <summary>이 보드의 fw 규칙(순서대로 처음 맞은 것). 없으면 null.</summary>
        public FwRule FwFor(string board)
        {
            if (string.IsNullOrEmpty(board)) return null;
            foreach (var r in Fw)
            {
                try { if (r.Board.IsMatch(board)) return r; }
                catch (RegexMatchTimeoutException) { }
            }
            return null;
        }
        public IReadOnlyList<UsbLanRule> UsbLan { get; private set; } = Array.Empty<UsbLanRule>();

        /// <summary>이 보드의 USB-LAN 규칙(순서대로 처음 맞은 것). 없으면 null.</summary>
        public UsbLanRule UsbLanFor(string board)
        {
            if (string.IsNullOrEmpty(board)) return null;
            foreach (var r in UsbLan)
            {
                try { if (r.Board.IsMatch(board)) return r; }
                catch (RegexMatchTimeoutException) { }
            }
            return null;
        }

        /// <summary>이 보드의 `uart fw` 규칙(순서대로 처음 맞은 것). 없으면 null.</summary>
        public UsbUpdateRule UsbUpdateFor(string board)
        {
            if (string.IsNullOrEmpty(board)) return null;
            foreach (var r in UsbUpdate)
            {
                try { if (r.Board.IsMatch(board)) return r; }
                catch (RegexMatchTimeoutException) { }
            }
            return null;
        }

        public bool IsGeneric => Path == null && Name == null;

        public static readonly ProductProfile Generic = new ProductProfile();

        static readonly object gate = new object();
        static ProductProfile current;

        /// <summary>이 프로세스의 프로필(처음 부를 때 한 번 찾는다).</summary>
        public static ProductProfile Current { get { lock (gate) return current ??= Discover(); } }

        /// <summary>시험용: 이 프로필로 바꾸고 Dispose 때 이전 것으로 되돌린다(null = 일반 기본값).</summary>
        public static IDisposable Use(ProductProfile p)
        {
            lock (gate)
            {
                var old = current;
                current = p ?? Generic;
                return new Restore(old);
            }
        }

        sealed class Restore : IDisposable
        {
            readonly ProductProfile old;
            bool done;
            public Restore(ProductProfile old) { this.old = old; }
            public void Dispose() { lock (gate) { if (done) return; done = true; current = old; } }
        }

        public static ProductProfile Discover()
        {
            string env = Environment.GetEnvironmentVariable(EnvVar);
            if (env != null) return env.Length == 0 ? Generic : Load(env);
            string p;
            try { p = System.IO.Path.Combine(AppContext.BaseDirectory, FileName); }
            catch (Exception) { return Generic; }
            return File.Exists(p) ? Load(p) : Generic;
        }

        public static ProductProfile Load(string path)
        {
            try
            {
                var r = Parse(File.ReadAllText(path));
                r.Path = path;
                return r;
            }
            catch (ProfileException e) { return new ProductProfile { Path = path, Error = e.Message }; }
            catch (Exception e) { return new ProductProfile { Path = path, Error = e.GetType().Name + ": " + e.Message }; }
        }

        public sealed class ProfileException : Exception
        {
            public ProfileException(string m) : base(m) { }
        }

        static readonly JsonDocumentOptions Jsonc = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

        /// <summary>프로필 JSON 을 읽는다. 오류가 하나라도 있으면 ProfileException(오류를 '; ' 로 이음).</summary>
        public static ProductProfile Parse(string json)
        {
            var errs = new List<string>();
            var r = new ProductProfile();
            JsonDocument doc;
            try { doc = JsonDocument.Parse((json ?? "").TrimStart('﻿'), Jsonc); }
            catch (JsonException e) { throw new ProfileException(L.T("JSON 파싱 실패: " + e.Message, "JSON parse failed: " + e.Message)); }
            using (doc)
            {
                if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new ProfileException(L.T("최상위가 객체가 아님", "top level is not an object"));
                var added = new Dictionary<string, List<string>>(StringComparer.Ordinal);
                var codes = new List<AppCodeRule>();
                foreach (var p in doc.RootElement.EnumerateObject())
                {
                    switch (p.Name)
                    {
                        case "name":
                            if (p.Value.ValueKind == JsonValueKind.String) r.Name = p.Value.GetString();
                            else errs.Add(L.T("name: 문자열이어야 함", "name: must be a string"));
                            break;
                        case "loader_marker_re":
                            if (p.Value.ValueKind != JsonValueKind.String) { errs.Add(L.T("loader_marker_re: 문자열이어야 함", "loader_marker_re: must be a string")); break; }
                            r.LoaderMarkerRe = p.Value.GetString();
                            if (r.LoaderMarkerRe.Length > 0) CheckRe(errs, "loader_marker_re", r.LoaderMarkerRe);
                            break;
                        case "boot_re":
                        case "uboot_prompt_re":
                            if (p.Value.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(p.Value.GetString())) { errs.Add(L.T(p.Name + ": 비어 있지 않은 문자열이어야 함", p.Name + ": must be a non-empty string")); break; }
                            CheckRe(errs, p.Name, p.Value.GetString());
                            if (p.Name == "boot_re") r.BootRe = p.Value.GetString(); else r.UbootPromptRe = p.Value.GetString();
                            break;
                        case "event_patterns":
                            if (p.Value.ValueKind != JsonValueKind.Object) { errs.Add(L.T("event_patterns: 객체여야 함", "event_patterns: must be an object")); break; }
                            foreach (var k in p.Value.EnumerateObject())
                            {
                                if (!EventKinds.IsError(k.Name)) { errs.Add(L.T("event_patterns: 알 수 없는 종류 '" + k.Name + "'(" + string.Join("|", EventKinds.Errors) + ")", "event_patterns: unknown kind '" + k.Name + "' (" + string.Join("|", EventKinds.Errors) + ")")); continue; }
                                if (k.Value.ValueKind != JsonValueKind.Array) { errs.Add(L.T("event_patterns." + k.Name + ": 배열이어야 함", "event_patterns." + k.Name + ": must be an array")); continue; }
                                foreach (var x in k.Value.EnumerateArray())
                                {
                                    if (x.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(x.GetString())) { errs.Add(L.T("event_patterns." + k.Name + ": 비어 있지 않은 문자열만", "event_patterns." + k.Name + ": non-empty strings only")); continue; }
                                    if (!CheckRe(errs, "event_patterns." + k.Name, x.GetString())) continue;
                                    if (!added.TryGetValue(k.Name, out var l)) added[k.Name] = l = new List<string>();
                                    l.Add(x.GetString());
                                }
                            }
                            break;
                        case "app_codes":
                            if (p.Value.ValueKind != JsonValueKind.Array) { errs.Add(L.T("app_codes: 배열이어야 함", "app_codes: must be an array")); break; }
                            int i = 0;
                            foreach (var x in p.Value.EnumerateArray())
                            {
                                string w = "app_codes[" + i++ + "]";
                                if (x.ValueKind != JsonValueKind.Object) { errs.Add(L.T(w + ": 객체여야 함", w + ": must be an object")); continue; }
                                string re = null, code = null;
                                bool ok = true;
                                foreach (var f in x.EnumerateObject())
                                {
                                    if (f.Name == "re" && f.Value.ValueKind == JsonValueKind.String) re = f.Value.GetString();
                                    else if (f.Name == "code" && f.Value.ValueKind == JsonValueKind.String && f.Value.GetString().Length > 0) code = f.Value.GetString();
                                    else { errs.Add(L.T(w + ": 알 수 없거나 잘못된 키 '" + f.Name + "'(re: 문자열, code: 비어 있지 않은 문자열)", w + ": unknown or invalid key '" + f.Name + "' (re: string, code: non-empty string)")); ok = false; }
                                }
                                if (string.IsNullOrEmpty(re)) { errs.Add(L.T(w + ".re: 비어 있음", w + ".re: empty")); continue; }
                                if (!CheckRe(errs, w + ".re", re) || !ok) continue;
                                codes.Add(new AppCodeRule { Text = re, Code = code, Re = new Regex(re, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200)) });
                            }
                            break;
                        case "usb_update":
                            if (p.Value.ValueKind != JsonValueKind.Array) { errs.Add(L.T("usb_update: 배열이어야 함", "usb_update: must be an array")); break; }
                            int ui = 0;
                            var rules = new List<UsbUpdateRule>();
                            foreach (var x in p.Value.EnumerateArray())
                            {
                                var rule = ParseUsbUpdate(x, "usb_update[" + ui++ + "]", errs);
                                if (rule != null) rules.Add(rule);
                            }
                            r.UsbUpdate = rules;
                            break;
                        case "fw":
                            if (p.Value.ValueKind != JsonValueKind.Array) { errs.Add(L.T("fw: 배열이어야 함", "fw: must be an array")); break; }
                            int fi = 0;
                            var frules = new List<FwRule>();
                            foreach (var x in p.Value.EnumerateArray())
                            {
                                var rule = ParseFw(x, "fw[" + fi++ + "]", errs);
                                if (rule != null) frules.Add(rule);
                            }
                            r.Fw = frules;
                            break;
                        case "fw_nand":
                            if (p.Value.ValueKind != JsonValueKind.Array) { errs.Add(L.T("fw_nand: 배열이어야 함", "fw_nand: must be an array")); break; }
                            int ni = 0;
                            var nrules = new List<FwNandRule>();
                            foreach (var x in p.Value.EnumerateArray())
                            {
                                var rule = ParseFwNand(x, "fw_nand[" + ni++ + "]", errs);
                                if (rule != null) nrules.Add(rule);
                            }
                            r.FwNand = nrules;
                            break;
                        case "usb_lan":
                            if (p.Value.ValueKind != JsonValueKind.Array) { errs.Add(L.T("usb_lan: 배열이어야 함", "usb_lan: must be an array")); break; }
                            int li = 0;
                            var lrules = new List<UsbLanRule>();
                            foreach (var x in p.Value.EnumerateArray())
                            {
                                var rule = ParseUsbLan(x, "usb_lan[" + li++ + "]", errs);
                                if (rule != null) lrules.Add(rule);
                            }
                            r.UsbLan = lrules;
                            break;
                        default:
                            errs.Add(L.T("알 수 없는 키 '" + p.Name + "'(name|loader_marker_re|boot_re|uboot_prompt_re|event_patterns|app_codes|fw|fw_nand|usb_update|usb_lan)", "unknown key '" + p.Name + "' (name|loader_marker_re|boot_re|uboot_prompt_re|event_patterns|app_codes|fw|fw_nand|usb_update|usb_lan)"));
                            break;
                    }
                }
                // 같은 보드(board_re 글자 그대로 같음)의 fw.file_re 가 fw_nand 이미지 이름에도 맞으면 그 파일이 어느 방식으로 갈지 모호하다
                foreach (var f in r.Fw)
                    foreach (var n in r.FwNand.Where(n => n.BoardRe == f.BoardRe))
                        foreach (var name in n.Files.Concat(n.LoaderName != null ? new[] { n.LoaderName } : Array.Empty<string>()))
                        {
                            bool hit;
                            try { hit = f.File.IsMatch(name); } catch (RegexMatchTimeoutException) { hit = true; }
                            if (hit) errs.Add(L.T("fw.file_re 가 같은 보드(" + f.BoardRe + ")의 fw_nand 이미지 이름에도 맞음: " + name, "fw.file_re also matches a fw_nand image name of the same board (" + f.BoardRe + "): " + name));
                        }
                if (errs.Count > 0) throw new ProfileException(string.Join("; ", errs));
                var merged = new Dictionary<string, string[]>(StringComparer.Ordinal);
                foreach (var kv in EventKinds.GenericDefaults)
                    merged[kv.Key] = added.TryGetValue(kv.Key, out var l) ? kv.Value.Concat(l.Where(x => Array.IndexOf(kv.Value, x) < 0)).Distinct().ToArray() : kv.Value;
                r.EventDefaults = merged;
                r.AppCodes = codes;
                if (r.Name == null) r.Name = "";
            }
            return r;
        }

        /// <summary>보드 쪽 폴더: 절대 경로, 셸에 그대로 넣어도 되는 글자만, '..' 없음, 두 단계 이상(루트·최상위 폴더 통째로 지우지 않게).</summary>
        static readonly Regex SafeDir = new Regex(@"^(/[A-Za-z0-9_.-]+){2,}$", RegexOptions.CultureInvariant);
        /// <summary>send 의 토큰 문법({ENTER} 등)과 겹치는 글자 — intercept 에 있으면 다른 바이트가 나간다.</summary>
        static readonly Regex TxToken = new Regex(@"\{(ESC|ENTER|TAB|SPACE|BREAK|NONL|CTRL-[A-Z]|HEX:[0-9A-Fa-f]{2,})\}", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        /// <summary>빌드 구성 이름(fw.cfg·cables.&lt;id&gt;.fw_cfg): 영문·숫자로 시작, 영문·숫자·_ . - 128자까지.</summary>
        public static readonly Regex CfgName = new Regex(@"^[A-Za-z0-9][A-Za-z0-9_.-]{0,127}$", RegexOptions.CultureInvariant);

        static FwRule ParseFw(JsonElement x, string w, List<string> errs)
        {
            if (x.ValueKind != JsonValueKind.Object) { errs.Add(L.T(w + ": 객체여야 함", w + ": must be an object")); return null; }
            var r = new FwRule();
            int before = errs.Count;
            string Str(JsonProperty f)
            {
                if (f.Value.ValueKind == JsonValueKind.String && f.Value.GetString().Trim().Length > 0) return f.Value.GetString();
                errs.Add(L.T(w + "." + f.Name + ": 비어 있지 않은 문자열이어야 함", w + "." + f.Name + ": must be a non-empty string"));
                return null;
            }
            foreach (var f in x.EnumerateObject())
            {
                switch (f.Name)
                {
                    case "board_re": r.BoardRe = Str(f); break;
                    case "cfg": r.Cfg = Str(f); break;
                    case "cfg_file_re": r.CfgFileRe = Str(f); break;
                    case "dest_dir": r.DestDir = Str(f); break;
                    case "file_re": r.FileRe = Str(f); break;
                    case "version_cmd": r.VersionCmd = Str(f); break;
                    case "boot_marker_re": r.BootMarkerRe = Str(f); break;
                    case "update_timeout_s":
                        if (f.Value.ValueKind == JsonValueKind.Number && f.Value.TryGetInt32(out int n) && n >= 60 && n <= 3600) r.UpdateTimeoutS = n;
                        else errs.Add(L.T(w + ".update_timeout_s: 60~3600 정수", w + ".update_timeout_s: integer 60-3600"));
                        break;
                    default: errs.Add(L.T(w + ": 알 수 없는 키 '" + f.Name + "'", w + ": unknown key '" + f.Name + "'")); break;
                }
            }
            foreach (var (k, v) in new[] { ("board_re", r.BoardRe), ("cfg", r.Cfg), ("cfg_file_re", r.CfgFileRe), ("dest_dir", r.DestDir), ("file_re", r.FileRe) })
                if (v == null && !x.TryGetProperty(k, out _)) errs.Add(L.T(w + "." + k + ": 없음(꼭 필요)", w + "." + k + ": missing (required)"));
            if (r.BoardRe != null) CheckRe(errs, w + ".board_re", r.BoardRe);
            if (r.FileRe != null) CheckRe(errs, w + ".file_re", r.FileRe);
            if (!string.IsNullOrEmpty(r.BootMarkerRe)) CheckRe(errs, w + ".boot_marker_re", r.BootMarkerRe);
            if (r.Cfg != null && !CfgName.IsMatch(r.Cfg)) errs.Add(L.T(w + ".cfg: 영문·숫자로 시작하는 영문·숫자·_ . - 이름(128자까지)", w + ".cfg: a name of letters, digits, _ . - starting with a letter or digit (up to 128)"));
            if (r.CfgFileRe != null && CheckRe(errs, w + ".cfg_file_re", r.CfgFileRe) && new Regex(r.CfgFileRe).GetGroupNumbers().Length < 2)
                errs.Add(L.T(w + ".cfg_file_re: 구성 이름을 담는 묶음 ( ) 이 하나 있어야 함", w + ".cfg_file_re: needs one capture group ( ) for the configuration name"));
            if (r.DestDir != null && (!SafeDir.IsMatch(r.DestDir) || r.DestDir.Split('/').Contains("..") || r.DestDir.Split('/').Contains(".")))
                errs.Add(L.T(w + ".dest_dir: 두 단계 이상의 절대 경로(영문·숫자·_ . - 만, '..' 없음)", w + ".dest_dir: absolute path of two or more levels (letters, digits, _ . - only, no '..')"));
            if (errs.Count > before) return null;
            r.Board = new Regex(r.BoardRe, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
            r.File = new Regex(r.FileRe, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
            r.CfgFile = new Regex(r.CfgFileRe, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
            return r;
        }

        static UsbUpdateRule ParseUsbUpdate(JsonElement x, string w, List<string> errs)
        {
            if (x.ValueKind != JsonValueKind.Object) { errs.Add(L.T(w + ": 객체여야 함", w + ": must be an object")); return null; }
            var r = new UsbUpdateRule();
            int before = errs.Count;
            string Str(JsonProperty f)
            {
                if (f.Value.ValueKind == JsonValueKind.String && f.Value.GetString().Trim().Length > 0) return f.Value.GetString();
                errs.Add(L.T(w + "." + f.Name + ": 비어 있지 않은 문자열이어야 함", w + "." + f.Name + ": must be a non-empty string"));
                return null;
            }
            foreach (var f in x.EnumerateObject())
            {
                switch (f.Name)
                {
                    case "board_re": r.BoardRe = Str(f); break;
                    case "intercept_after_re": r.InterceptAfterRe = Str(f); break;
                    case "intercept": r.Intercept = Str(f); break;
                    case "intercept_check": r.InterceptCheck = Str(f); break;
                    case "intercept_tries":
                        if (f.Value.ValueKind == JsonValueKind.Number && f.Value.TryGetInt32(out int n) && n >= 1 && n <= 10) r.InterceptTries = n;
                        else errs.Add(L.T(w + ".intercept_tries: 1~10 정수", w + ".intercept_tries: integer 1-10"));
                        break;
                    case "gadget_on": r.GadgetOn = Str(f); break;
                    case "gadget_off": r.GadgetOff = Str(f); break;
                    case "stage_dir": r.StageDir = Str(f); break;
                    default:
                        errs.Add(L.T(w + ": 알 수 없는 키 '" + f.Name + "'", w + ": unknown key '" + f.Name + "'"));
                        break;
                }
            }
            foreach (var (k, v) in new[] { ("board_re", r.BoardRe), ("intercept_after_re", r.InterceptAfterRe), ("intercept", r.Intercept), ("intercept_check", r.InterceptCheck),
                                           ("gadget_on", r.GadgetOn), ("gadget_off", r.GadgetOff), ("stage_dir", r.StageDir) })
                if (v == null && !x.TryGetProperty(k, out _)) errs.Add(L.T(w + "." + k + ": 없음(꼭 필요)", w + "." + k + ": missing (required)"));
            if (r.BoardRe != null) CheckRe(errs, w + ".board_re", r.BoardRe);
            if (r.InterceptAfterRe != null) CheckRe(errs, w + ".intercept_after_re", r.InterceptAfterRe);
            if (r.Intercept != null && (r.Intercept.IndexOfAny(new[] { '\r', '\n' }) >= 0 || TxToken.IsMatch(r.Intercept)))
                errs.Add(L.T(w + ".intercept: 한 줄이어야 하고 {ENTER} 같은 토큰을 쓸 수 없음", w + ".intercept: must be one line without tokens such as {ENTER}"));
            if (r.GadgetOn != null && (!r.GadgetOn.Contains("{image}") || !r.GadgetOn.Contains("{serial}")))
                errs.Add(L.T(w + ".gadget_on: {image} 와 {serial} 이 있어야 함", w + ".gadget_on: must contain {image} and {serial}"));
            if (r.StageDir != null && (!SafeDir.IsMatch(r.StageDir) || r.StageDir.Split('/').Contains("..") || r.StageDir.Split('/').Contains(".")))
                errs.Add(L.T(w + ".stage_dir: 두 단계 이상의 절대 경로(영문·숫자·_ . - 만, '..' 없음)", w + ".stage_dir: absolute path of two or more levels (letters, digits, _ . - only, no '..')"));
            if (errs.Count > before) return null;
            r.Board = new Regex(r.BoardRe, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
            return r;
        }

        static readonly Regex SafeIface = new Regex(@"^[a-z][a-z0-9]{0,14}$", RegexOptions.CultureInvariant);
        /// <summary>보드 셸에 그대로 넣어도 되는 파일 이름(FwPlan.SafeName 과 같은 규칙).</summary>
        static readonly Regex SafeFile = new Regex(@"^[A-Za-z0-9][A-Za-z0-9._+-]{0,127}$", RegexOptions.CultureInvariant);
        /// <summary>dry_run_args: 셸에 그대로 이어 붙는 updater 인자.</summary>
        static readonly Regex DryArgs = new Regex(@"^[A-Za-z0-9][A-Za-z0-9 ._=-]{0,63}$", RegexOptions.CultureInvariant);
        /// <summary>--parts 이름 · updater 모드 인자.</summary>
        static readonly Regex SafeWord = new Regex(@"^[a-z0-9][a-z0-9._-]{0,31}$", RegexOptions.CultureInvariant);

        static FwNandRule ParseFwNand(JsonElement x, string w, List<string> errs)
        {
            if (x.ValueKind != JsonValueKind.Object) { errs.Add(L.T(w + ": 객체여야 함", w + ": must be an object")); return null; }
            var r = new FwNandRule();
            int before = errs.Count;
            string Str(JsonProperty f)
            {
                string v = f.Value.ValueKind == JsonValueKind.String ? f.Value.GetString() : null;
                if (v != null && v.Trim().Length > 0 && v.IndexOfAny(new[] { '\r', '\n' }) < 0) return v;
                errs.Add(L.T(w + "." + f.Name + ": 비어 있지 않은 한 줄 문자열이어야 함", w + "." + f.Name + ": must be a non-empty one-line string"));
                return null;
            }
            // 보드 명령: 제어문자 없음(Arbiter 와 같은 규칙). run 으로 보내는 것은 허브가 덧붙이는 글자까지 900B 안에 들게 이스케이프 뒤 700B 까지.
            // 쓰기 스크립트(write_prepare·write_check·write_cmd)는 파일로 올리므로 길이 제한 없음
            string Cmd(JsonProperty f, bool viaRun)
            {
                string v = Str(f);
                if (v == null) return null;
                if (v.Any(ch => ch < 0x20 || ch == 0x7f)) { errs.Add(L.T(w + "." + f.Name + ": 제어문자(탭 포함)를 쓸 수 없음", w + "." + f.Name + ": control characters (tab included) are not allowed")); return null; }
                if (viaRun && System.Text.Encoding.UTF8.GetByteCount(v.Replace("'", "'\\''")) > 700) { errs.Add(L.T(w + "." + f.Name + ": 너무 김(이스케이프 뒤 700B 까지)", w + "." + f.Name + ": too long (up to 700 B after escaping)")); return null; }
                return v;
            }
            int Int(JsonProperty f, int lo, int hi, int dflt)
            {
                if (f.Value.ValueKind == JsonValueKind.Number && f.Value.TryGetInt32(out int n) && n >= lo && n <= hi) return n;
                errs.Add(L.T(w + "." + f.Name + ": " + lo + "~" + hi + " 정수", w + "." + f.Name + ": integer " + lo + "-" + hi));
                return dflt;
            }
            List<string> Names(JsonProperty f)
            {
                var l = new List<string>();
                if (f.Value.ValueKind != JsonValueKind.Array) { errs.Add(L.T(w + "." + f.Name + ": 배열이어야 함", w + "." + f.Name + ": must be an array")); return l; }
                foreach (var e in f.Value.EnumerateArray())
                {
                    string v = e.ValueKind == JsonValueKind.String ? e.GetString() : null;
                    if (v == null || !SafeFile.IsMatch(v)) { errs.Add(L.T(w + "." + f.Name + ": 파일 이름은 영문·숫자로 시작하는 영문·숫자·. _ + - 만", w + "." + f.Name + ": file names of letters, digits, . _ + - starting with a letter or digit")); continue; }
                    if (l.Contains(v)) { errs.Add(L.T(w + "." + f.Name + ": 같은 이름이 두 번: " + v, w + "." + f.Name + ": duplicate name: " + v)); continue; }
                    l.Add(v);
                }
                return l;
            }
            Dictionary<string, string> Map(JsonProperty f, Regex key, Regex val)
            {
                var d = new Dictionary<string, string>(StringComparer.Ordinal);
                if (f.Value.ValueKind != JsonValueKind.Object) { errs.Add(L.T(w + "." + f.Name + ": 객체여야 함", w + "." + f.Name + ": must be an object")); return d; }
                foreach (var e in f.Value.EnumerateObject())
                {
                    string v = e.Value.ValueKind == JsonValueKind.String ? e.Value.GetString() : null;
                    if (!key.IsMatch(e.Name) || v == null || !val.IsMatch(v)) { errs.Add(L.T(w + "." + f.Name + ": 잘못된 항목 '" + e.Name + "'", w + "." + f.Name + ": invalid entry '" + e.Name + "'")); continue; }
                    d[e.Name] = v;
                }
                return d;
            }
            foreach (var f in x.EnumerateObject())
            {
                switch (f.Name)
                {
                    case "board_re": r.BoardRe = Str(f); break;
                    case "cfg": r.Cfg = Str(f); break;
                    case "cfg_file_re": r.CfgFileRe = Str(f); break;
                    case "files": r.Files = Names(f); break;
                    case "parts": r.Parts = Map(f, SafeWord, SafeFile); break;
                    case "single_modes": r.SingleModes = Map(f, SafeFile, SafeWord); break;
                    case "multi_needs_any": r.MultiNeedsAny = Names(f); break;
                    case "loader_file": r.LoaderFile = Str(f); break;
                    case "never_files": r.NeverFiles = Names(f); break;
                    case "never_re": r.NeverRe = Str(f); break;
                    case "dest_dir": r.DestDir = Str(f); break;
                    case "tools_check": r.ToolsCheck = Cmd(f, true); break;
                    case "idle_check": r.IdleCheck = Cmd(f, true); break;
                    case "write_prepare": r.WritePrepare = Cmd(f, false); break;
                    case "write_check": r.WriteCheck = Cmd(f, false); break;
                    case "write_restore": r.WriteRestore = Cmd(f, true); break;
                    case "write_cmd": r.WriteCmd = Cmd(f, false); break;
                    case "dry_run_args":
                        r.DryRunArgs = Str(f);
                        if (r.DryRunArgs != null && !DryArgs.IsMatch(r.DryRunArgs)) { errs.Add(L.T(w + ".dry_run_args: 영문·숫자·공백·. _ = - 만(64자까지)", w + ".dry_run_args: letters, digits, spaces, . _ = - only (up to 64)")); r.DryRunArgs = null; }
                        break;
                    case "dry_run_check": r.DryRunCheck = Cmd(f, true); break;
                    case "recovery_off": r.RecoveryOff = Cmd(f, true); break;
                    case "done_re": r.DoneRe = Str(f); break;
                    case "fail_re": r.FailRe = Str(f); break;
                    case "write_timeout_s": r.WriteTimeoutS = Int(f, 30, 3600, 300); break;
                    case "reboot_cmd":
                        r.RebootCmd = Cmd(f, true);
                        if (r.RebootCmd != null && TxToken.IsMatch(r.RebootCmd)) { errs.Add(L.T(w + ".reboot_cmd: {ENTER} 같은 토큰을 쓸 수 없음(send 로 보냄)", w + ".reboot_cmd: tokens such as {ENTER} are not allowed (sent with send)")); r.RebootCmd = null; }
                        break;
                    case "version_cmd": r.VersionCmd = Cmd(f, true); break;
                    case "boot_marker_re": r.BootMarkerRe = Str(f); break;
                    case "update_timeout_s": r.UpdateTimeoutS = Int(f, 60, 3600, 240); break;
                    default: errs.Add(L.T(w + ": 알 수 없는 키 '" + f.Name + "'", w + ": unknown key '" + f.Name + "'")); break;
                }
            }
            foreach (var k in new[] { "board_re", "cfg", "cfg_file_re", "files", "dest_dir", "write_cmd", "done_re" })
                if (!x.TryGetProperty(k, out _)) errs.Add(L.T(w + "." + k + ": 없음(꼭 필요)", w + "." + k + ": missing (required)"));
            if (x.TryGetProperty("files", out _) && r.Files.Count == 0) errs.Add(L.T(w + ".files: 비어 있음", w + ".files: empty"));
            if (r.BoardRe != null) CheckRe(errs, w + ".board_re", r.BoardRe);
            if (r.Cfg != null && !CfgName.IsMatch(r.Cfg)) errs.Add(L.T(w + ".cfg: 영문·숫자로 시작하는 영문·숫자·_ . - 이름(128자까지)", w + ".cfg: a name of letters, digits, _ . - starting with a letter or digit (up to 128)"));
            if (r.CfgFileRe != null && CheckRe(errs, w + ".cfg_file_re", r.CfgFileRe) && new Regex(r.CfgFileRe).GetGroupNumbers().Length < 2)
                errs.Add(L.T(w + ".cfg_file_re: 구성 이름을 담는 묶음 ( ) 이 하나 있어야 함", w + ".cfg_file_re: needs one capture group ( ) for the configuration name"));
            foreach (var (k, v) in new[] { ("done_re", r.DoneRe), ("fail_re", r.FailRe), ("never_re", r.NeverRe), ("boot_marker_re", r.BootMarkerRe) })
                if (!string.IsNullOrEmpty(v)) CheckRe(errs, w + "." + k, v);
            if (r.DestDir != null && (!SafeDir.IsMatch(r.DestDir) || r.DestDir.Split('/').Contains("..") || r.DestDir.Split('/').Contains(".")))
                errs.Add(L.T(w + ".dest_dir: 두 단계 이상의 절대 경로(영문·숫자·_ . - 만, '..' 없음)", w + ".dest_dir: absolute path of two or more levels (letters, digits, _ . - only, no '..')"));
            bool loaderOk = r.LoaderFile != null && !r.LoaderFile.StartsWith("/", StringComparison.Ordinal) && r.LoaderFile.Split('/').All(seg => SafeFile.IsMatch(seg));
            if (r.LoaderFile != null && !loaderOk)
                errs.Add(L.T(w + ".loader_file: 빌드 폴더 기준 상대 경로(영문·숫자·. _ + - 이름, '..' 없음)", w + ".loader_file: a path relative to the build folder (names of letters, digits, . _ + -, no '..')"));
            string ln = loaderOk ? r.LoaderName : null;
            var known = new HashSet<string>(r.Files, StringComparer.Ordinal);
            if (ln != null) known.Add(ln);
            if (ln != null && r.Files.Contains(ln)) errs.Add(L.T(w + ".loader_file: files 에 같은 이름이 있음(로더는 --loader 일 때만): " + ln, w + ".loader_file: the same name is in files (the loader goes only with --loader): " + ln));
            foreach (var n in r.NeverFiles.Where(n => known.Contains(n, StringComparer.OrdinalIgnoreCase))) errs.Add(L.T(w + ".never_files: 올리는 파일과 겹침: " + n, w + ".never_files: overlaps a file to upload: " + n));
            if (!string.IsNullOrEmpty(r.NeverRe))
            {
                Regex nr = null;
                try { nr = new Regex(r.NeverRe, RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(200)); } catch (ArgumentException) { }
                if (nr != null) foreach (var n in known.Where(k => nr.IsMatch(k))) errs.Add(L.T(w + ".never_re: 올리는 파일 이름에도 맞음: " + n, w + ".never_re: also matches a file to upload: " + n));
            }
            foreach (var kv in r.Parts.Where(kv => !r.Files.Contains(kv.Value))) errs.Add(L.T(w + ".parts." + kv.Key + ": files 에 없는 파일 " + kv.Value, w + ".parts." + kv.Key + ": file not in files: " + kv.Value));
            foreach (var k in r.SingleModes.Keys.Where(k => !known.Contains(k))) errs.Add(L.T(w + ".single_modes: files·loader_file 에 없는 파일 " + k, w + ".single_modes: file not in files or loader_file: " + k));
            foreach (var n in r.MultiNeedsAny.Where(n => !known.Contains(n))) errs.Add(L.T(w + ".multi_needs_any: files·loader_file 에 없는 파일 " + n, w + ".multi_needs_any: file not in files or loader_file: " + n));
            if (errs.Count > before) return null;
            r.Board = new Regex(r.BoardRe, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
            r.CfgFile = new Regex(r.CfgFileRe, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
            r.Done = new Regex(r.DoneRe, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
            if (!string.IsNullOrEmpty(r.FailRe)) r.Fail = new Regex(r.FailRe, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
            if (!string.IsNullOrEmpty(r.NeverRe)) r.Never = new Regex(r.NeverRe, RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(200));   // FAT: 대소문자 무시
            return r;
        }

        static UsbLanRule ParseUsbLan(JsonElement x, string w, List<string> errs)
        {
            if (x.ValueKind != JsonValueKind.Object) { errs.Add(L.T(w + ": 객체여야 함", w + ": must be an object")); return null; }
            var r = new UsbLanRule();
            int before = errs.Count;
            string Str(JsonProperty f)
            {
                string v = f.Value.ValueKind == JsonValueKind.String ? f.Value.GetString() : null;
                if (v != null && v.Trim().Length > 0 && v.IndexOfAny(new[] { '\r', '\n' }) < 0) return v;
                errs.Add(L.T(w + "." + f.Name + ": 비어 있지 않은 한 줄 문자열이어야 함", w + "." + f.Name + ": must be a non-empty one-line string"));
                return null;
            }
            foreach (var f in x.EnumerateObject())
            {
                switch (f.Name)
                {
                    case "board_re": r.BoardRe = Str(f); break;
                    case "power_on": r.PowerOn = Str(f); break;
                    case "power_off": r.PowerOff = Str(f); break;
                    case "ext_vbus_check": r.ExtVbusCheck = Str(f); break;
                    case "iface": r.Iface = Str(f); break;
                    case "inbox": r.Inbox = Str(f); break;
                    case "min_uptime_s":
                        if (f.Value.ValueKind == JsonValueKind.Number && f.Value.TryGetInt32(out int n) && n >= 0 && n <= 600) r.MinUptimeS = n;
                        else errs.Add(L.T(w + ".min_uptime_s: 0~600 정수", w + ".min_uptime_s: integer 0-600"));
                        break;
                    default: errs.Add(L.T(w + ": 알 수 없는 키 '" + f.Name + "'", w + ": unknown key '" + f.Name + "'")); break;
                }
            }
            foreach (var (k, v) in new[] { ("board_re", r.BoardRe), ("power_on", r.PowerOn), ("inbox", r.Inbox) })
                if (v == null && !x.TryGetProperty(k, out _)) errs.Add(L.T(w + "." + k + ": 없음(꼭 필요)", w + "." + k + ": missing (required)"));
            if (r.BoardRe != null) CheckRe(errs, w + ".board_re", r.BoardRe);
            if (r.Iface != null && !SafeIface.IsMatch(r.Iface)) errs.Add(L.T(w + ".iface: 영문 소문자·숫자 15자 이하(예: eth0)", w + ".iface: lowercase letters and digits, up to 15 (e.g. eth0)"));
            if (r.Inbox != null && (!SafeDir.IsMatch(r.Inbox) || r.Inbox.Split('/').Contains("..") || r.Inbox.Split('/').Contains(".")))
                errs.Add(L.T(w + ".inbox: 두 단계 이상의 절대 경로(영문·숫자·_ . - 만, '..' 없음)", w + ".inbox: absolute path of two or more levels (letters, digits, _ . - only, no '..')"));
            if (errs.Count > before) return null;
            r.Board = new Regex(r.BoardRe, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
            return r;
        }

        static bool CheckRe(List<string> errs, string where, string re)
        {
            try { _ = new Regex(re, RegexOptions.CultureInvariant); return true; }
            catch (ArgumentException e) { errs.Add(L.T(where + ": 정규식 오류: " + e.Message, where + ": regex error: " + e.Message)); return false; }
        }

        /// <summary>앱 오류 줄의 코드(규칙 중 처음 맞은 것). 없으면 null.</summary>
        public string AppCode(string line)
        {
            foreach (var r in AppCodes)
            {
                try { var m = r.Re.Match(line ?? ""); if (m.Success) return r.Code ?? m.Value; }
                catch (RegexMatchTimeoutException) { }
            }
            return null;
        }

        /// <summary>hub status 의 profile 필드: 프로필이 없으면 null.</summary>
        public JObj StatusJson()
        {
            if (IsGeneric) return null;
            var o = new JObj().Set("name", Name ?? "").Set("path", Path);
            return Error == null ? o.Null("error") : o.Set("error", Error);
        }
    }
}
