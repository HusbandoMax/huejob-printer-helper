// HueJob printer helper.
//
// Watches Bambu Lab printers on this network and passes what they are doing to
// HueJob, so its Printer panel can sound the alarm and say which spools to swap
// at each pause, from anywhere.
//
// It connects to each printer the way Bambu Studio does on a home network (MQTT
// over TLS on port 8883, with the printer's LAN access code) and only listens:
// it sends a printer nothing but a request for its status. When a print starts
// it also fetches that print's file from the printer (FTPS on port 990, the
// same access code) to read the swap sheet HueJob wrote into it, so it can say
// what to swap even for a print sent from another computer. It posts HueJob the
// printers' states (layer, printing or paused, time left) over HTTPS, with the
// helper key from HueJob's Printer panel. Nothing on this network is opened to
// the internet. Access codes and the key are kept on this PC only, encrypted
// for this Windows user.
//
// It also sounds the alarm itself, on this PC: when a print pauses for a swap
// it plays a sound and shows which spools to swap, and another sound when a
// print finishes. With "Only on this PC" it sends HueJob nothing at all.
//
// Built with the C# compiler that comes with Windows (see build.cmd): it needs
// the .NET Framework 4 that Windows 10 and 11 already have, and nothing else.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Media;
using System.Runtime.InteropServices;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("HueJob printer helper")]
[assembly: AssemblyDescription("Passes what your Bambu Lab printers are doing to HueJob")]
[assembly: AssemblyProduct("HueJob")]
[assembly: AssemblyCompany("HusbandoMax")]
[assembly: AssemblyCopyright("HusbandoMax")]
[assembly: AssemblyVersion("1.7.15.0")]
[assembly: AssemblyFileVersion("1.7.15.0")]

namespace HueJob
{
    /**
     * Whether this build may tell a printer to pause and resume, for the AMS check.
     * The helper HueJob hands out does (build.cmd defines PRINTER_CONTROL); "build.cmd
     * listen" builds one that only listens: it checks the spools and sounds the alarm,
     * and the print is resumed on the printer or in Bambu Handy.
     */
    static class HelperBuild
    {
#if PRINTER_CONTROL
        public static readonly bool CanControl = true;
#else
        public static readonly bool CanControl = false;
#endif
    }

    /** This build's version. publish.ps1 writes it, here and in the assembly version above. */
    static class HelperVersion
    {
        public const string Number = "1.7.15";
    }

    /**
     * Finds newer helpers on the public GitHub releases and puts one in this copy's place. A running
     * exe cannot be overwritten but can be renamed, so this copy steps aside as NAME.old.exe, the new
     * one takes its name, and the new one deletes the old when it starts.
     */
    static class Updater
    {
        public const string Releases = "https://github.com/HusbandoMax/huejob-printer-helper/releases";
        const string Api = "https://api.github.com/repos/HusbandoMax/huejob-printer-helper/releases?per_page=20";
        const string Asset = "HueJobPrinterHelper.exe";

        public class Release
        {
            public string Version = "", Notes = "", Url = "", Page = "";
            public bool Test;
        }

        public static Version Parse(string text)
        {
            string t = (text ?? "").Trim().TrimStart('v', 'V');
            int dash = t.IndexOf('-');
            if (dash >= 0) t = t.Substring(0, dash);
            Version v;
            if (!System.Version.TryParse(t.Contains(".") ? t : t + ".0", out v)) return null;
            return new Version(Math.Max(0, v.Major), Math.Max(0, v.Minor), Math.Max(0, v.Build));
        }

        /** The newest release above this one, test builds included when asked for; null when there is none. */
        public static Release Newer(bool includeTests)
        {
            HttpWebRequest request = (HttpWebRequest)WebRequest.Create(Api);
            request.UserAgent = "HueJobPrinterHelper/" + HelperVersion.Number;
            request.Accept = "application/vnd.github+json";
            request.Timeout = 20000;
            string text;
            using (WebResponse response = request.GetResponse())
            using (StreamReader reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
                text = reader.ReadToEnd();
            object[] all = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.DeserializeObject(text) as object[];
            Version mine = Parse(HelperVersion.Number);
            Release best = null;
            Version bestVersion = mine;
            if (all == null) return null;
            foreach (object item in all)
            {
                Dictionary<string, object> r = item as Dictionary<string, object>;
                if (r == null || true.Equals(Get(r, "draft"))) continue;
                bool test = true.Equals(Get(r, "prerelease"));
                if (test && !includeTests) continue;
                Version v = Parse(Convert.ToString(Get(r, "tag_name")));
                if (v == null || bestVersion != null && v <= bestVersion) continue;
                string url = null;
                object[] assets = Get(r, "assets") as object[];
                if (assets != null)
                    foreach (object a in assets)
                    {
                        Dictionary<string, object> asset = a as Dictionary<string, object>;
                        if (asset != null && string.Equals(Convert.ToString(Get(asset, "name")), Asset, StringComparison.OrdinalIgnoreCase))
                            url = Convert.ToString(Get(asset, "browser_download_url"));
                    }
                if (string.IsNullOrEmpty(url) || !url.StartsWith("https://github.com/HusbandoMax/huejob-printer-helper/", StringComparison.OrdinalIgnoreCase)) continue;
                best = new Release();
                best.Version = v.ToString(3);
                best.Notes = Convert.ToString(Get(r, "body")).TrimStart((char)0xFEFF).Trim();
                best.Url = url;
                best.Page = Convert.ToString(Get(r, "html_url"));
                best.Test = test;
                bestVersion = v;
            }
            return best;
        }

        static object Get(Dictionary<string, object> d, string key)
        {
            object value;
            return d.TryGetValue(key, out value) ? value : null;
        }

        static string Exe { get { return Application.ExecutablePath; } }

        static string Beside(string ending)
        {
            return Path.Combine(Path.GetDirectoryName(Exe), Path.GetFileNameWithoutExtension(Exe) + ending);
        }

        /** Downloads a release beside this copy, reporting progress from 0 to 1; returns its path. */
        public static string Download(Release release, Action<double> progress)
        {
            string path = Beside(".new.exe");
            if (File.Exists(path)) File.Delete(path);
            HttpWebRequest request = (HttpWebRequest)WebRequest.Create(release.Url);
            request.UserAgent = "HueJobPrinterHelper/" + HelperVersion.Number;
            request.Timeout = 30000;
            using (WebResponse response = request.GetResponse())
            using (Stream from = response.GetResponseStream())
            using (FileStream to = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
            {
                long total = response.ContentLength;
                byte[] buffer = new byte[65536];
                long done = 0;
                int count;
                while ((count = from.Read(buffer, 0, buffer.Length)) > 0)
                {
                    to.Write(buffer, 0, count);
                    done += count;
                    if (total > 0 && progress != null) progress((double)done / total);
                }
            }
            // A Windows program starts "MZ"; anything else (an error page, a blocked file) is not used.
            byte[] head = new byte[2];
            using (FileStream check = File.OpenRead(path))
            {
                if (check.Length < 100000 || check.Read(head, 0, 2) < 2 || head[0] != 'M' || head[1] != 'Z')
                    throw new IOException("The download is not the helper.");
            }
            return path;
        }

        /** Puts the downloaded copy in this one's place; this one keeps running until it closes. */
        public static void Swap(string downloaded)
        {
            string old = Beside(".old.exe");
            if (File.Exists(old)) File.Delete(old);
            File.Move(Exe, old);
            try
            {
                File.Move(downloaded, Exe);
            }
            catch
            {
                File.Move(old, Exe);
                throw;
            }
        }

        /** Deletes what an update left behind. */
        public static void CleanUp()
        {
            foreach (string ending in new[] { ".old.exe", ".new.exe" })
            {
                try { string path = Beside(ending); if (File.Exists(path)) File.Delete(path); } catch { }
            }
        }
    }

    // ---- Settings -------------------------------------------------------------------

    public class SavedPrinter
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string Ip { get; set; }
        public string Serial { get; set; }
        public string AccessCode { get; set; }
        /** Resume by itself when the camera finds no build plate marker at the start. */
        public bool? SkipPlate { get; set; }
    }

    public class SavedSettings
    {
        public string Url { get; set; }
        public string Key { get; set; }
        public bool StartWithWindows { get; set; }
        public List<SavedPrinter> Printers { get; set; }
        public bool LocalOnly { get; set; }
        public bool AlarmsOff { get; set; }
        public string AlarmSound { get; set; }
        public string AlarmFile { get; set; }
        public string FinishSound { get; set; }
        public string FinishFile { get; set; }
        public int? Volume { get; set; }
        public int? RepeatSeconds { get; set; }
        public bool? CheckAms { get; set; }
        public bool? PauseAtStart { get; set; }
        public bool? AutoConfirm { get; set; }
        /** No longer used (the start pause is only for a mismatch); kept so older settings files still read. */
        public bool? SkipMatchingStart { get; set; }
        public bool? PrintLevelBed { get; set; }
        public bool? PrintTimelapse { get; set; }
        public bool? PrintFlowCali { get; set; }
        public bool? PrintLayerInspect { get; set; }
        public string WatchFolder { get; set; }
        public bool? ShowFiles { get; set; }
        public string FilesFolder { get; set; }
        public string BambuStudio { get; set; }
        public bool OfferTestBuilds { get; set; }
        public string SkippedVersion { get; set; }
        /** The main window's place: left, top, width, height, and 1 when maximised. */
        public int[] Window { get; set; }
    }

    public class PrinterSettings
    {
        public string Id;
        public string Name;
        public string Ip;
        public string Serial;
        public string AccessCode;
        /** Resume by itself when the camera finds no build plate marker at the start, and sound nothing. */
        public bool SkipPlate;
    }

    static class Secret
    {
        public static string Protect(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            byte[] sealedBytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(text), null, DataProtectionScope.CurrentUser);
            return Convert.ToBase64String(sealedBytes);
        }

        public static string Unprotect(string blob)
        {
            if (string.IsNullOrEmpty(blob)) return "";
            try
            {
                byte[] plain = ProtectedData.Unprotect(Convert.FromBase64String(blob), null, DataProtectionScope.CurrentUser);
                return Encoding.UTF8.GetString(plain);
            }
            catch
            {
                return "";
            }
        }
    }

    class Settings
    {
        public static string FilePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "HueJobPrinterHelper", "helper.json");

        public string Url = "";
        public string Key = "";
        public bool StartWithWindows;
        public List<PrinterSettings> Printers = new List<PrinterSettings>();
        /** Send HueJob nothing: watch and sound the alarm on this PC only. */
        public bool LocalOnly;
        public bool AlarmsOn = true;
        public string AlarmSound = "chime";
        public string AlarmFile = "";
        public string FinishSound = "fanfare";
        public string FinishFile = "";
        public int Volume = 70;
        public int RepeatSeconds = 30;
        /** Check the AMS against the print's swap sheet, before printing and at each pause. */
        public bool CheckAms = true;
        /** Pause the printer before the first layer until the spools are confirmed. */
        public bool PauseAtStart = true;
        /** Resume by itself, after a short countdown, when everything matches. */
        public bool AutoConfirm;
        /** Let the print start without the start pause when every slot already matches. */
        /** The options a print sent from the helper starts with: the last ones used. */
        public bool PrintLevelBed = true, PrintTimelapse, PrintFlowCali, PrintLayerInspect = true;
        /** A folder watched for sliced files to offer to print; empty when none. */
        public string WatchFolder = "";
        /** Show the files panel: print files in a folder, newest first. */
        public bool ShowFiles = true;
        /** The folder the files panel lists; empty for the watched folder or Downloads. */
        public string FilesFolder = "";
        /** Where Bambu Studio is, when it is not where it installs. */
        public string BambuStudio = "";
        /** Offer test builds (GitHub pre-releases) as updates, not only full releases. */
        public bool OfferTestBuilds;
        /** A version the user chose to skip; not offered again unless they check by hand. */
        public string SkippedVersion = "";
        /** The main window's place when last closed: left, top, width, height, and 1 when maximised; null for the default. */
        public int[] Window;

        public static Settings Load()
        {
            Settings settings = new Settings();
            try
            {
                if (!File.Exists(FilePath)) return settings;
                SavedSettings saved = new JavaScriptSerializer().Deserialize<SavedSettings>(File.ReadAllText(FilePath, Encoding.UTF8));
                if (saved == null) return settings;
                settings.Url = saved.Url ?? "";
                settings.Key = Secret.Unprotect(saved.Key);
                settings.StartWithWindows = saved.StartWithWindows;
                settings.LocalOnly = saved.LocalOnly;
                settings.AlarmsOn = !saved.AlarmsOff;
                if (!string.IsNullOrEmpty(saved.AlarmSound)) settings.AlarmSound = saved.AlarmSound;
                if (!string.IsNullOrEmpty(saved.FinishSound)) settings.FinishSound = saved.FinishSound;
                settings.AlarmFile = saved.AlarmFile ?? "";
                settings.FinishFile = saved.FinishFile ?? "";
                if (saved.Volume.HasValue) settings.Volume = Math.Max(0, Math.Min(100, saved.Volume.Value));
                if (saved.RepeatSeconds.HasValue) settings.RepeatSeconds = Math.Max(0, Math.Min(600, saved.RepeatSeconds.Value));
                if (saved.CheckAms.HasValue) settings.CheckAms = saved.CheckAms.Value;
                if (saved.PauseAtStart.HasValue) settings.PauseAtStart = saved.PauseAtStart.Value;
                if (saved.AutoConfirm.HasValue) settings.AutoConfirm = saved.AutoConfirm.Value;
                if (saved.PrintLevelBed.HasValue) settings.PrintLevelBed = saved.PrintLevelBed.Value;
                if (saved.PrintTimelapse.HasValue) settings.PrintTimelapse = saved.PrintTimelapse.Value;
                if (saved.PrintFlowCali.HasValue) settings.PrintFlowCali = saved.PrintFlowCali.Value;
                if (saved.PrintLayerInspect.HasValue) settings.PrintLayerInspect = saved.PrintLayerInspect.Value;
                settings.WatchFolder = saved.WatchFolder ?? "";
                if (saved.ShowFiles.HasValue) settings.ShowFiles = saved.ShowFiles.Value;
                settings.FilesFolder = saved.FilesFolder ?? "";
                settings.BambuStudio = saved.BambuStudio ?? "";
                settings.OfferTestBuilds = saved.OfferTestBuilds;
                settings.SkippedVersion = saved.SkippedVersion ?? "";
                settings.Window = saved.Window != null && saved.Window.Length == 5 ? saved.Window : null;
                if (saved.Printers != null)
                {
                    foreach (SavedPrinter p in saved.Printers)
                    {
                        if (p == null || string.IsNullOrEmpty(p.Serial)) continue;
                        PrinterSettings printer = new PrinterSettings();
                        printer.Id = string.IsNullOrEmpty(p.Id) ? p.Serial : p.Id;
                        printer.Name = p.Name ?? p.Serial;
                        printer.Ip = p.Ip ?? "";
                        printer.Serial = p.Serial;
                        printer.AccessCode = Secret.Unprotect(p.AccessCode);
                        printer.SkipPlate = p.SkipPlate == true;
                        settings.Printers.Add(printer);
                    }
                }
            }
            catch
            {
                // Unreadable settings start afresh.
            }
            return settings;
        }

        public void Save()
        {
            SavedSettings saved = new SavedSettings();
            saved.Url = Url;
            saved.Key = Secret.Protect(Key);
            saved.StartWithWindows = StartWithWindows;
            saved.LocalOnly = LocalOnly;
            saved.AlarmsOff = !AlarmsOn;
            saved.AlarmSound = AlarmSound;
            saved.AlarmFile = AlarmFile;
            saved.FinishSound = FinishSound;
            saved.FinishFile = FinishFile;
            saved.Volume = Volume;
            saved.RepeatSeconds = RepeatSeconds;
            saved.CheckAms = CheckAms;
            saved.PauseAtStart = PauseAtStart;
            saved.AutoConfirm = AutoConfirm;
            saved.PrintLevelBed = PrintLevelBed;
            saved.PrintTimelapse = PrintTimelapse;
            saved.PrintFlowCali = PrintFlowCali;
            saved.PrintLayerInspect = PrintLayerInspect;
            saved.WatchFolder = WatchFolder;
            saved.ShowFiles = ShowFiles;
            saved.FilesFolder = FilesFolder;
            saved.BambuStudio = BambuStudio;
            saved.OfferTestBuilds = OfferTestBuilds;
            saved.SkippedVersion = SkippedVersion;
            saved.Window = Window;
            saved.Printers = new List<SavedPrinter>();
            foreach (PrinterSettings p in Printers)
            {
                SavedPrinter s = new SavedPrinter();
                s.Id = p.Id;
                s.Name = p.Name;
                s.Ip = p.Ip;
                s.Serial = p.Serial;
                s.AccessCode = Secret.Protect(p.AccessCode);
                if (p.SkipPlate) s.SkipPlate = true;
                saved.Printers.Add(s);
            }
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
            File.WriteAllText(FilePath, new JavaScriptSerializer().Serialize(saved), Encoding.UTF8);
        }
    }

    // ---- One printer ----------------------------------------------------------------

    class PrinterLink
    {
        static readonly string[] Fields = {
            "gcode_state", "layer_num", "total_layer_num", "mc_percent", "mc_remaining_time",
            "subtask_name", "gcode_file", "print_error", "stg_cur", "nozzle_temper", "nozzle_target_temper"
        };

        public readonly PrinterSettings Settings;
        readonly object gate = new object();
        readonly object writeGate = new object();
        readonly Dictionary<string, object> print = new Dictionary<string, object>();
        bool connected;
        string error = "Connecting…";
        // The swap sheet read from the print's own file, for the print it was read from.
        string jobKey = "";
        string jobName = "";
        List<string> jobSheet;
        /** The print's colour bands, from the bed up, when its file lists them. */
        List<string> jobBands;
        string jobError = "";
        /** Where the sheet came from: the print's file, or HueJob's saved notes. */
        string jobSource = "";
        int jobTries;
        /**
         * The notes HueJob kept for a printer when its 3MF was downloaded, as swap-sheet
         * lines, and the name they were saved under; null when there are none or the
         * helper is not linked. Set by the window.
         */
        public delegate List<string> NotesFetcher(string printerId, out string name);
        public static NotesFetcher SavedNotes;
        DateTime jobTriedAt = DateTime.MinValue;
        bool jobBusy;
        // The AMS: each unit's trays by id, with the fields last reported for each.
        readonly SortedDictionary<int, SortedDictionary<int, Dictionary<string, object>>> ams =
            new SortedDictionary<int, SortedDictionary<int, Dictionary<string, object>>>();
        /**
         * Which slots have filament in their feeder, bit (unit * 4 + tray), from the AMS
         * report's tray_exist_bits; -1 until the printer says. Unlike a slot's details,
         * which the printer keeps from the spool's tag until it reads a new one (and it
         * does not read tags while paused), this follows the feeder's sensor.
         */
        long trayExist = -1;
        /** The AMS's tray_now: the slot being fed, numbered from 0 across units; -1 for none or unknown. */
        int trayNow = -1;
        long trayReading = -1;
        /** The printer's health messages (HMS), as "0700_8010_0002_0001". */
        List<string> hms = new List<string>();
        /** Counts prints started while the helper watched, so a print run again under the same name is new. */
        int run;
        string lastState = "";
        string requestTopic = "";
        volatile bool stopped;
        TcpClient tcp;
        SslStream ssl;

        public PrinterLink(PrinterSettings settings)
        {
            Settings = settings;
        }

        public void Start()
        {
            Thread thread = new Thread(Run);
            thread.IsBackground = true;
            thread.Name = "printer " + Settings.Name;
            thread.Start();
        }

        public void Stop()
        {
            stopped = true;
            Close();
        }

        void Close()
        {
            try { if (ssl != null) ssl.Dispose(); } catch { }
            try { if (tcp != null) tcp.Close(); } catch { }
        }

        /** What HueJob is sent for this printer. */
        public Dictionary<string, object> Snapshot()
        {
            lock (gate)
            {
                Dictionary<string, object> state = new Dictionary<string, object>();
                state["id"] = Settings.Id;
                state["name"] = Settings.Name;
                state["connected"] = connected;
                state["error"] = connected ? "" : error;
                state["print"] = new Dictionary<string, object>(print);
                List<object> units = new List<object>();
                foreach (AmsUnitView unit in AmsUnits())
                {
                    List<object> trays = new List<object>();
                    foreach (AmsTrayView tray in unit.Trays)
                    {
                        Dictionary<string, object> t = new Dictionary<string, object>();
                        t["tray"] = tray.Tray;
                        t["empty"] = tray.Empty;
                        t["type"] = tray.Type;
                        t["name"] = tray.Name;
                        t["colour"] = tray.Colour;
                        t["tagged"] = tray.Tagged;
                        t["idx"] = tray.Idx;
                        if (tray.Present >= 0) t["present"] = tray.Present == 1;
                        if (tray.Reading) t["reading"] = true;
                        if (tray.Remain >= 0) t["remain"] = tray.Remain;
                        if (tray.Loaded) t["loaded"] = true;
                        trays.Add(t);
                    }
                    Dictionary<string, object> u = new Dictionary<string, object>();
                    u["unit"] = unit.Unit;
                    u["trays"] = trays;
                    units.Add(u);
                }
                state["ams"] = units;
                if (hms.Count > 0) state["hms"] = new List<string>(hms);
                // Whether HueJob's Printer panel may offer to resume this printer through the helper.
                state["canResume"] = HelperBuild.CanControl;
                // This helper takes "loaded": the wanted rolls are in though the AMS has not read them.
                state["canTell"] = true;
                // This helper takes plateSkipOn/Off, and whether it carries on past a missing plate marker.
                state["canSkipPlate"] = HelperBuild.CanControl;
                if (Settings.SkipPlate && HelperBuild.CanControl) state["skipPlate"] = true;
                if (jobName.Length > 0)
                {
                    Dictionary<string, object> job = new Dictionary<string, object>();
                    job["name"] = jobName;
                    if (jobSheet != null) job["sheet"] = jobSheet;
                    if (jobBands != null && jobBands.Count > 0) job["bands"] = jobBands;
                    if (jobError.Length > 0) job["error"] = jobError;
                    state["job"] = job;
                }
                return state;
            }
        }

        /** What this PC's alarm needs to know about the printer now. */
        public PrinterView View()
        {
            lock (gate)
            {
                PrinterView view = new PrinterView();
                view.Id = Settings.Id;
                view.Name = Settings.Name;
                view.Connected = connected;
                view.State = connected ? Text("gcode_state") : "";
                view.Layer = Number("layer_num");
                view.TotalLayers = Number("total_layer_num");
                view.RemainingMin = Number("mc_remaining_time");
                view.Stage = Number("stg_cur");
                view.Percent = Number("mc_percent");
                view.Nozzle = Number("nozzle_temper");
                view.NozzleTarget = Number("nozzle_target_temper");
                view.File = Text("subtask_name");
                view.Ams = AmsUnits();
                view.Error = Number("print_error");
                view.Hms = new List<string>(hms);
                view.Run = run;
                view.Sheet = jobSheet == null ? null : SwapSheet.Parse(jobSheet);
                view.Bands = jobBands == null ? new List<ColourBand>() : ColourBand.Parse(jobBands);
                view.SheetError = jobError;
                view.SheetSource = jobSource;
                return view;
            }
        }

        static object Get(Dictionary<string, object> fields, string key)
        {
            object value;
            return fields != null && fields.TryGetValue(key, out value) ? value : null;
        }

        static object[] List(object value)
        {
            object[] items = value as object[];
            if (items != null) return items;
            System.Collections.ArrayList list = value as System.Collections.ArrayList;
            return list != null ? list.ToArray() : null;
        }

        /**
         * Takes the "ams" part of a report into what is known of the AMS. A printer
         * may send only the unit or tray that changed, so units and trays merge by
         * id; a tray sent with nothing but its id has been emptied.
         */
        /** Everything the printer has reported, merged, for RawReport. */
        readonly Dictionary<string, object> rawReport = new Dictionary<string, object>();

        void MergeAms(object raw)
        {
            long bits;
            if (HexBits(Get(raw as Dictionary<string, object>, "tray_exist_bits"), out bits)) trayExist = bits;
            if (HexBits(Get(raw as Dictionary<string, object>, "tray_reading_bits"), out bits)) trayReading = bits;
            int now;
            if (int.TryParse(Convert.ToString(Get(raw as Dictionary<string, object>, "tray_now")), out now))
                trayNow = now >= 0 && now < 254 ? now : -1;
            object[] units = List(Get(raw as Dictionary<string, object>, "ams"));
            if (units == null) return;
            foreach (object u in units)
            {
                Dictionary<string, object> unit = u as Dictionary<string, object>;
                int id;
                if (unit == null || !int.TryParse(Convert.ToString(Get(unit, "id")), out id) || id < 0 || id > 127) continue;
                SortedDictionary<int, Dictionary<string, object>> trays;
                if (!ams.TryGetValue(id, out trays))
                {
                    trays = new SortedDictionary<int, Dictionary<string, object>>();
                    ams[id] = trays;
                }
                object[] items = List(Get(unit, "tray"));
                if (items == null) continue;
                foreach (object t in items)
                {
                    Dictionary<string, object> tray = t as Dictionary<string, object>;
                    int index;
                    if (tray == null || !int.TryParse(Convert.ToString(Get(tray, "id")), out index) || index < 0 || index > 3) continue;
                    if (tray.Count == 1)
                    {
                        trays[index] = new Dictionary<string, object>();
                        continue;
                    }
                    Dictionary<string, object> kept;
                    if (!trays.TryGetValue(index, out kept))
                    {
                        kept = new Dictionary<string, object>();
                        trays[index] = kept;
                    }
                    foreach (KeyValuePair<string, object> pair in tray) kept[pair.Key] = pair.Value;
                }
            }
        }

        static bool HexBits(object value, out long bits)
        {
            bits = 0;
            string text = Convert.ToString(value).Trim();
            return text.Length > 0 && text.Length <= 15 &&
                long.TryParse(text, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out bits);
        }

        /** The printer's health messages: each an attribute and a code, written as Bambu's wiki writes them. */
        static List<string> ReadHms(object raw)
        {
            List<string> codes = new List<string>();
            object[] items = List(raw);
            if (items == null) return codes;
            foreach (object item in items)
            {
                Dictionary<string, object> entry = item as Dictionary<string, object>;
                if (entry == null) continue;
                try
                {
                    long attr = Convert.ToInt64(Get(entry, "attr")), code = Convert.ToInt64(Get(entry, "code"));
                    codes.Add(string.Format("{0:X4}_{1:X4}_{2:X4}_{3:X4}", (attr >> 16) & 0xFFFF, attr & 0xFFFF, (code >> 16) & 0xFFFF, code & 0xFFFF));
                }
                catch
                {
                    // A message this cannot read.
                }
            }
            return codes;
        }

        /** What each AMS slot holds, numbered as a swap sheet numbers slots. Call inside the lock. */
        List<AmsUnitView> AmsUnits()
        {
            List<AmsUnitView> units = new List<AmsUnitView>();
            foreach (KeyValuePair<int, SortedDictionary<int, Dictionary<string, object>>> unit in ams)
            {
                AmsUnitView view = new AmsUnitView();
                view.Unit = unit.Key;
                foreach (KeyValuePair<int, Dictionary<string, object>> tray in unit.Value)
                {
                    AmsTrayView t = new AmsTrayView();
                    t.Unit = unit.Key;
                    t.Tray = tray.Key;
                    t.Slot = unit.Key * 4 + tray.Key + 1;
                    t.Type = Convert.ToString(Get(tray.Value, "tray_type")).Trim();
                    t.Empty = t.Type.Length == 0;
                    t.Name = Convert.ToString(Get(tray.Value, "tray_sub_brands")).Trim();
                    t.Colour = t.Empty ? "" : AmsCheck.HexColour(Convert.ToString(Get(tray.Value, "tray_color")));
                    t.Tagged = Convert.ToString(Get(tray.Value, "tag_uid")).Trim().Trim('0').Length > 0;
                    t.Idx = Convert.ToString(Get(tray.Value, "tray_info_idx")).Trim();
                    int bit = unit.Key * 4 + tray.Key;
                    t.Present = trayExist < 0 || bit > 62 ? -1 : (int)((trayExist >> bit) & 1);
                    t.Reading = trayReading > 0 && bit <= 62 && ((trayReading >> bit) & 1) == 1;
                    int remain;
                    if (!t.Empty && t.Tagged && int.TryParse(Convert.ToString(Get(tray.Value, "remain")), out remain) && remain >= 0 && remain <= 100)
                        t.Remain = remain;
                    t.Loaded = trayNow == bit;
                    int trayState;
                    t.State = int.TryParse(Convert.ToString(Get(tray.Value, "state")), out trayState) ? trayState : -1;
                    view.Trays.Add(t);
                }
                units.Add(view);
            }
            return units;
        }

        /**
         * Sets the nozzle temperature (0 turns the heater off) with one G-code line; the printer
         * takes it while a print is paused, for pulling out stuck filament. False when not sent.
         */
        public bool Heat(int temp)
        {
#if !PRINTER_CONTROL
            return false;
#else
            if (temp < 0 || temp > 280) return false;
            lock (gate)
            {
                if (!connected || requestTopic.Length == 0) return false;
            }
            try
            {
                string body = "{\"print\":{\"sequence_id\":\"" + (Environment.TickCount & 0xFFFF) +
                    "\",\"command\":\"gcode_line\",\"param\":\"M104 S" + temp + "\\n\"}}";
                Write(Packet(0x30, Concat(Str(requestTopic), Encoding.UTF8.GetBytes(body))));
                PauseCodes.Log(string.Format("{0:yyyy-MM-dd HH:mm:ss}\t{1}\tset the nozzle to {2} C", DateTime.Now, Settings.Name, temp));
                AmsHistory.Write(Settings.Id, "helper set the nozzle to " + temp + " C");
                return true;
            }
            catch
            {
                return false;
            }
#endif
        }

        /** Sends the printer a command: "pause" or "resume". False when it could not be sent. */
        public bool Send(string command)
        {
#if !PRINTER_CONTROL
            return false;
#else
            if (command != "pause" && command != "resume") return false;
            lock (gate)
            {
                if (!connected || requestTopic.Length == 0) return false;
            }
            try
            {
                string body = "{\"print\":{\"sequence_id\":\"" + (Environment.TickCount & 0xFFFF) +
                    "\",\"command\":\"" + command + "\",\"param\":\"\"}}";
                Write(Packet(0x30, Concat(Str(requestTopic), Encoding.UTF8.GetBytes(body))));
                AmsHistory.Write(Settings.Id, "helper sent " + command);
                return true;
            }
            catch
            {
                return false;
            }
#endif
        }

        /**
         * Asks the AMS to read the tag of the spool in a slot, as Bambu Studio's button
         * for it does. False when it could not be sent.
         */
        /**
         * Starts a sliced file already on the printer's storage. The choice's mapping gives, for each of
         * the project's filaments (index 0 is filament 1), the AMS slot it prints from (0 for AMS 1 slot 1)
         * or -1 when the plate does not use it. False when it could not be sent.
         */
        public bool StartPrint(string fileName, string url, PrintChoice choice)
        {
#if !PRINTER_CONTROL
            return false;
#else
            lock (gate)
            {
                if (!connected || requestTopic.Length == 0) return false;
            }
            try
            {
                JavaScriptSerializer json = new JavaScriptSerializer();
                string task = fileName;
                foreach (string end in new[] { ".gcode.3mf", ".3mf" })
                    if (task.EndsWith(end, StringComparison.OrdinalIgnoreCase)) { task = task.Substring(0, task.Length - end.Length); break; }
                Dictionary<string, object> command = new Dictionary<string, object>();
                command["sequence_id"] = Convert.ToString(Environment.TickCount & 0xFFFF);
                command["command"] = "project_file";
                int plate = choice.Plate;
                int[] mapping = choice.Mapping;
                bool levelBed = choice.LevelBed;
                command["param"] = "Metadata/plate_" + plate + ".gcode";
                command["project_id"] = "0";
                command["profile_id"] = "0";
                command["task_id"] = "0";
                command["subtask_id"] = "0";
                command["subtask_name"] = task;
                command["file"] = fileName;
                command["url"] = url;
                command["md5"] = "";
                command["timelapse"] = choice.Timelapse;
                command["bed_type"] = string.IsNullOrEmpty(choice.BedType) ? "auto" : choice.BedType;
                command["bed_levelling"] = levelBed;
                command["bed_leveling"] = levelBed;
                command["flow_cali"] = choice.FlowCali;
                command["vibration_cali"] = false;
                command["layer_inspect"] = choice.LayerInspect;
                command["use_ams"] = true;
                command["ams_mapping"] = mapping;
                Dictionary<string, object> body = new Dictionary<string, object>();
                body["print"] = command;
                lock (gate)
                {
                    // Remembered so the swap check uses this file's own sheet, or knows it has none.
                    sentTask = task;
                    sentSheet = choice.Sheet;
                    sentPath = choice.Path;
                }
                Write(Packet(0x30, Concat(Str(requestTopic), Encoding.UTF8.GetBytes(json.Serialize(body)))));
                PauseCodes.Log(string.Format("{0:yyyy-MM-dd HH:mm:ss}\t{1}\tstarted {2} ({3}), plate {4}, slots {5}", DateTime.Now, Settings.Name,
                    fileName, url, plate, string.Join(",", Array.ConvertAll(mapping, m => m < 0 ? "-" : Convert.ToString(m + 1)))));
                return true;
            }
            catch
            {
                return false;
            }
#endif
        }

        /** The printer's state word, such as RUNNING or FINISH. */
        public string State()
        {
            lock (gate)
            {
                object value;
                return print.TryGetValue("gcode_state", out value) ? Convert.ToString(value) : "";
            }
        }

        public bool ReadTag(int unit, int tray)
        {
#if !PRINTER_CONTROL
            return false;
#else
            if (unit < 0 || unit > 127 || tray < 0 || tray > 3) return false;
            lock (gate)
            {
                if (!connected || requestTopic.Length == 0) return false;
            }
            try
            {
                string body = "{\"print\":{\"sequence_id\":\"" + (Environment.TickCount & 0xFFFF) +
                    "\",\"command\":\"ams_get_rfid\",\"ams_id\":" + unit + ",\"slot_id\":" + tray + "}}";
                Write(Packet(0x30, Concat(Str(requestTopic), Encoding.UTF8.GetBytes(body))));
                PauseCodes.Log(string.Format("{0:yyyy-MM-dd HH:mm:ss}	{1}	asked the AMS to read slot {2}", DateTime.Now, Settings.Name, unit * 4 + tray + 1));
                return true;
            }
            catch
            {
                return false;
            }
#endif
        }

        string Text(string field)
        {
            object value;
            return print.TryGetValue(field, out value) && value != null ? Convert.ToString(value) : "";
        }

        int Number(string field)
        {
            object value;
            if (!print.TryGetValue(field, out value) || value == null) return -1;
            try { return Convert.ToInt32(value); } catch { return -1; }
        }

        public string StatusLine()
        {
            lock (gate)
            {
                if (!connected) return error;
                object stateName;
                if (!print.TryGetValue("gcode_state", out stateName)) return "Connected, waiting for the printer";
                object layer, total, percent;
                print.TryGetValue("layer_num", out layer);
                print.TryGetValue("total_layer_num", out total);
                print.TryGetValue("mc_percent", out percent);
                string text = Plain(Convert.ToString(stateName));
                if (layer != null && total != null && Convert.ToString(total) != "0")
                    text += string.Format(", layer {0} of {1}", layer, total);
                if (percent != null && Convert.ToString(stateName) == "RUNNING") text += string.Format(", {0}%", percent);
                return text;
            }
        }

        static string Plain(string state)
        {
            switch (state)
            {
                case "RUNNING": return "Printing";
                case "PAUSE": return "Paused";
                case "FINISH": return "Finished";
                case "FAILED": return "Failed";
                case "PREPARE": return "Getting ready";
                case "IDLE": return "Idle";
                default: return state;
            }
        }

        /** The last print this helper sent: its name on the printer, its file's swap sheet (null when none) and its path. */
        string sentTask, sentPath;
        List<string> sentSheet;

        static string Simple(string text)
        {
            StringBuilder kept = new StringBuilder();
            foreach (char c in (text ?? "").ToLowerInvariant()) if ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9')) kept.Append(c);
            return kept.ToString();
        }

        /** Whether saved notes are for the print the printer names: the same rule as the Printer panel's. */
        public static bool SameJob(string notesName, string task)
        {
            string a = Simple(System.Text.RegularExpressions.Regex.Replace(notesName ?? "", @"\.(gcode\.)?3mf$|\.gcode$", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase));
            string b = Simple(System.Text.RegularExpressions.Regex.Replace(task ?? "", @"\.(gcode\.)?3mf$|\.gcode$", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase));
            if (a.Length == 0 || b.Length == 0) return true;
            int head = Math.Min(10, Math.Min(a.Length, b.Length));
            return a.Substring(0, head) == b.Substring(0, head);
        }

        /** Reads the swap sheet from the print's file once per print, in the background. */
        void MaybeReadJob()
        {
            string task, file, state;
            lock (gate)
            {
                object value;
                task = print.TryGetValue("subtask_name", out value) ? Convert.ToString(value) : "";
                file = print.TryGetValue("gcode_file", out value) ? Convert.ToString(value) : "";
                state = print.TryGetValue("gcode_state", out value) ? Convert.ToString(value) : "";
                if (task.Length == 0 || (state != "RUNNING" && state != "PAUSE" && state != "PREPARE")) return;
                string key = task + "|" + file;
                if (key != jobKey)
                {
                    jobKey = key;
                    jobName = task;
                    jobSheet = null;
                    jobBands = null;
                    jobError = "";
                    jobSource = "";
                    jobTries = 0;
                    jobTriedAt = DateTime.MinValue;
                }
                // A few tries a couple of minutes apart; a print without a sheet is not asked again.
                if (jobBusy || jobSheet != null || jobTries >= 3 || (DateTime.UtcNow - jobTriedAt).TotalSeconds < 120) return;
                jobBusy = true;
                jobTries++;
                jobTriedAt = DateTime.UtcNow;
            }
            string mine = task + "|" + file;
            Thread reading = new Thread(delegate ()
            {
                List<string> sheet = null;
                string failure = "";
                string source = "";
                bool sentByUs = false;
                string sentFrom = "";
                lock (gate)
                {
                    if (sentTask != null && sentTask == task)
                    {
                        sentByUs = true;
                        sentFrom = sentPath;
                        sheet = sentSheet == null ? null : new List<string>(sentSheet);
                    }
                }
                if (sentByUs)
                {
                    if (sheet == null) failure = "This print was not made in HueJob, so it has no swap sheet. The helper sent it from " + sentFrom + ".";
                    else source = "Read from " + sentFrom + ", which the helper sent.";
                }
                else try
                {
                    string looked;
                    sheet = JobReader.Read(Settings, task, file, out looked);
                    if (sheet == null) failure = "This print was not made in HueJob, so it has no swap sheet. " + looked;
                    else source = looked;
                }
                catch (Exception e)
                {
                    Exception inner = e;
                    while (inner.InnerException != null) inner = inner.InnerException;
                    failure = inner.Message;
                }
                // The notes HueJob kept when the 3MF was downloaded, when the print's file has none. Not for
                // a file this helper sent: it read that file itself, and the last download's notes would
                // belong to another print and pause this one for nothing.
                if (sheet == null && !sentByUs && SavedNotes != null)
                {
                    try
                    {
                        string name;
                        List<string> saved = SavedNotes(Settings.Id, out name);
                        // Only notes named for this print: a print made elsewhere has no pauses or colours.
                        if (saved != null && SameJob(name, task))
                        {
                            sheet = saved;
                            source = "From the swap notes HueJob kept when " + name + " was downloaded (" + failure.TrimEnd('.') + ").";
                            failure = "";
                        }
                    }
                    catch
                    {
                        // No notes to fall back on; the failure stands.
                    }
                }
                lock (gate)
                {
                    jobBusy = false;
                    if (jobKey != mine) return;
                    jobBands = null;
                    int split = sheet == null ? -1 : sheet.IndexOf(JobReader.BandsStart);
                    if (split >= 0)
                    {
                        jobBands = sheet.GetRange(split + 1, sheet.Count - split - 1);
                        sheet = sheet.GetRange(0, split);
                    }
                    jobSheet = sheet;
                    jobError = failure;
                    jobSource = source;
                    if (sheet == null && failure.StartsWith("This print was not made")) jobTries = 3;
                }
            });
            reading.IsBackground = true;
            reading.Start();
        }

        void Run()
        {
            int wait = 5;
            while (!stopped)
            {
                try
                {
                    RunOnce();
                }
                catch (Exception e)
                {
                    if (stopped) return;
                    Exception inner = e;
                    while (inner.InnerException != null) inner = inner.InnerException;
                    lock (gate)
                    {
                        if (connected) wait = 5;
                        connected = false;
                        error = inner.Message;
                    }
                }
                finally
                {
                    Close();
                }
                for (int i = 0; i < wait * 10 && !stopped; i++) Thread.Sleep(100);
                wait = Math.Min(wait * 2, 60);
            }
        }

        static byte[] Str(string text)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            return Concat(new byte[] { (byte)(bytes.Length >> 8), (byte)(bytes.Length & 255) }, bytes);
        }

        static byte[] Concat(params byte[][] parts)
        {
            int size = 0;
            foreach (byte[] part in parts) size += part.Length;
            byte[] all = new byte[size];
            int at = 0;
            foreach (byte[] part in parts)
            {
                Buffer.BlockCopy(part, 0, all, at, part.Length);
                at += part.Length;
            }
            return all;
        }

        static byte[] Packet(byte type, byte[] body)
        {
            List<byte> head = new List<byte>();
            head.Add(type);
            int length = body.Length;
            do
            {
                int digit = length % 128;
                length /= 128;
                if (length > 0) digit |= 128;
                head.Add((byte)digit);
            } while (length > 0);
            return Concat(head.ToArray(), body);
        }

        void Write(byte[] bytes)
        {
            lock (writeGate)
            {
                ssl.Write(bytes, 0, bytes.Length);
                ssl.Flush();
            }
        }

        static void ReadFully(Stream stream, byte[] buffer)
        {
            int at = 0;
            while (at < buffer.Length)
            {
                int count = stream.Read(buffer, at, buffer.Length - at);
                if (count <= 0) throw new IOException("The printer closed the connection.");
                at += count;
            }
        }

        void RunOnce()
        {
            string ip = Settings.Ip;
            tcp = new TcpClient();
            IAsyncResult opening = tcp.BeginConnect(ip, 8883, null, null);
            if (!opening.AsyncWaitHandle.WaitOne(10000))
                throw new Exception("No answer from the printer at " + ip + ". Check the IP address and that the printer is on.");
            tcp.EndConnect(opening);
            // The printer's certificate is its own; the access code is what proves it is yours.
            ssl = new SslStream(tcp.GetStream(), false, delegate { return true; });
            ssl.ReadTimeout = 15000;
            ssl.AuthenticateAsClient(ip, null, SslProtocols.Tls12, false);

            Write(Packet(0x10, Concat(Str("MQTT"), new byte[] { 4, 0xC2, 0, 30 },
                Str("huejob-helper-" + Settings.Id), Str("bblp"), Str(Settings.AccessCode))));

            string reportTopic = "device/" + Settings.Serial + "/report";
            requestTopic = "device/" + Settings.Serial + "/request";
            byte[] pushall = Packet(0x30, Concat(Str(requestTopic),
                Encoding.UTF8.GetBytes("{\"pushing\":{\"sequence_id\":\"0\",\"command\":\"pushall\",\"version\":1,\"push_target\":1}}")));
            JavaScriptSerializer json = new JavaScriptSerializer();
            json.MaxJsonLength = 8 * 1024 * 1024;

            // Keeps the connection alive and asks for the full state now and then.
            bool live = true;
            Thread keeper = new Thread(delegate ()
            {
                DateTime lastPing = DateTime.UtcNow;
                DateTime lastPushall = DateTime.UtcNow;
                while (live && !stopped)
                {
                    Thread.Sleep(500);
                    bool isConnected;
                    lock (gate) isConnected = connected;
                    if (!isConnected) continue;
                    try
                    {
                        if ((DateTime.UtcNow - lastPing).TotalSeconds >= 24)
                        {
                            Write(new byte[] { 0xC0, 0 });
                            lastPing = DateTime.UtcNow;
                        }
                        if ((DateTime.UtcNow - lastPushall).TotalMinutes >= 5)
                        {
                            Write(pushall);
                            lastPushall = DateTime.UtcNow;
                        }
                    }
                    catch
                    {
                        return;
                    }
                }
            });
            keeper.IsBackground = true;
            keeper.Start();
            try
            {
                while (!stopped)
                {
                    int first = ssl.ReadByte();
                    if (first < 0) throw new IOException("The printer closed the connection.");
                    int length = 0;
                    int multiplier = 1;
                    int digit;
                    do
                    {
                        digit = ssl.ReadByte();
                        if (digit < 0) throw new IOException("The printer closed the connection.");
                        length += (digit & 127) * multiplier;
                        multiplier *= 128;
                    } while ((digit & 128) != 0);
                    byte[] body = new byte[length];
                    ReadFully(ssl, body);
                    int type = first >> 4;
                    if (type == 2)
                    {
                        if (body.Length < 2 || body[1] != 0)
                            throw new Exception("The printer turned the connection down. Check the access code: it changes when LAN mode is switched on or off.");
                        lock (gate)
                        {
                            connected = true;
                            error = "";
                        }
                        // Reports come often while printing; a long silence means the link is gone.
                        ssl.ReadTimeout = 90000;
                        Write(Packet(0x82, Concat(new byte[] { 0, 1 }, Str(reportTopic), new byte[] { 0 })));
                        Write(pushall);
                    }
                    else if (type == 3 && body.Length >= 2)
                    {
                        int topicLength = body[0] * 256 + body[1];
                        if (body.Length < 2 + topicLength) continue;
                        string topic = Encoding.UTF8.GetString(body, 2, topicLength);
                        int skip = 2 + topicLength + ((((first & 15) >> 1) & 3) > 0 ? 2 : 0);
                        if (topic != reportTopic || body.Length <= skip) continue;
                        try
                        {
                            Dictionary<string, object> report = json.DeserializeObject(
                                Encoding.UTF8.GetString(body, skip, body.Length - skip)) as Dictionary<string, object>;
                            object printObject;
                            if (report == null || !report.TryGetValue("print", out printObject)) continue;
                            Dictionary<string, object> fields = printObject as Dictionary<string, object>;
                            if (fields == null) continue;
                            RawReport.Add(Settings, rawReport, fields, Encoding.UTF8.GetString(body, skip, body.Length - skip));
                            string logLine = null;
                            lock (gate)
                            {
                                foreach (string field in Fields)
                                {
                                    object value;
                                    if (fields.TryGetValue(field, out value) && value != null) print[field] = value;
                                }
                                object amsReport;
                                if (fields.TryGetValue("ams", out amsReport)) MergeAms(amsReport);
                                object hmsReport;
                                if (fields.TryGetValue("hms", out hmsReport)) hms = ReadHms(hmsReport);
                                string state = Text("gcode_state");
                                if (state.Length > 0 && state != lastState)
                                {
                                    // A print starting after a finished, failed, cancelled or idle one is a new print,
                                    // even under the same name: its sheet is read again and its checks start afresh.
                                    bool wasDone = lastState == "FINISH" || lastState == "FAILED" || lastState == "IDLE";
                                    bool isOn = state == "PREPARE" || state == "RUNNING" || state == "PAUSE";
                                    if (wasDone && isOn)
                                    {
                                        run++;
                                        jobKey = "";
                                    }
                                    if (state == "PAUSE" || state == "FAILED")
                                        logLine = string.Format("{0:yyyy-MM-dd HH:mm:ss}\t{1}\t{2}\tlayer {3}\tstage {4}\terror {5}\thms {6}\t{7}",
                                            DateTime.Now, Settings.Name, state, Number("layer_num"), Number("stg_cur"),
                                            PauseCodes.Hex(Number("print_error")), string.Join(",", hms.ToArray()), Text("subtask_name"));
                                    lastState = state;
                                }
                            }
                            if (logLine != null) PauseCodes.Log(logLine);
                            MaybeReadJob();
                        }
                        catch
                        {
                            // A report this cannot read; the next one may be.
                        }
                    }
                }
            }
            finally
            {
                live = false;
            }
        }
    }

    // ---- The print's own swap sheet ----------------------------------------------------

    /** A small FTPS client: the printer's file access, encrypted from the start (port 990). */
    class Ftps : IDisposable
    {
        readonly string host;
        readonly TcpClient control;
        readonly SslStream ssl;
        readonly StreamReader reader;

        public Ftps(string host, string accessCode)
        {
            this.host = host;
            control = Open(host, 990);
            ssl = Secure(control);
            reader = new StreamReader(ssl, Encoding.ASCII);
            Expect(220);
            Send("USER bblp", 331, 230);
            Send("PASS " + accessCode, 230);
            Send("PBSZ 0", 200);
            Send("PROT P", 200);
            Send("TYPE I", 200);
        }

        static TcpClient Open(string host, int port)
        {
            TcpClient tcp = new TcpClient();
            IAsyncResult opening = tcp.BeginConnect(host, port, null, null);
            if (!opening.AsyncWaitHandle.WaitOne(10000)) throw new Exception("The printer's file access did not answer.");
            tcp.EndConnect(opening);
            return tcp;
        }

        SslStream Secure(TcpClient tcp)
        {
            SslStream stream = new SslStream(tcp.GetStream(), false, delegate { return true; });
            stream.ReadTimeout = 30000;
            stream.WriteTimeout = 30000;
            // The same name for every connection lets Windows resume the TLS session,
            // which the printer's file server asks of its data connections.
            stream.AuthenticateAsClient(host, null, SslProtocols.Tls12, false);
            return stream;
        }

        string Reply()
        {
            string line = reader.ReadLine();
            if (line == null) throw new IOException("The printer's file access closed the connection.");
            if (line.Length >= 4 && line[3] == '-')
            {
                string end = line.Substring(0, 3) + " ";
                string next;
                do
                {
                    next = reader.ReadLine();
                    if (next == null) throw new IOException("The printer's file access closed the connection.");
                } while (!next.StartsWith(end));
                return next;
            }
            return line;
        }

        string Expect(params int[] codes)
        {
            string line = Reply();
            int code;
            if (line.Length < 3 || !int.TryParse(line.Substring(0, 3), out code) || Array.IndexOf(codes, code) < 0)
                throw new IOException("The printer's file access said: " + line);
            return line;
        }

        void Write(string command)
        {
            byte[] bytes = Encoding.ASCII.GetBytes(command + "\r\n");
            ssl.Write(bytes, 0, bytes.Length);
            ssl.Flush();
        }

        string Send(string command, params int[] codes)
        {
            Write(command);
            return Expect(codes);
        }

        /** Runs a command that sends data back, and returns the data, up to `limit` bytes. */
        byte[] Transfer(string command, int limit)
        {
            string pasv = Send("PASV", 227);
            int open = pasv.IndexOf('('), close = pasv.IndexOf(')');
            string[] parts = pasv.Substring(open + 1, close - open - 1).Split(',');
            int port = int.Parse(parts[4].Trim()) * 256 + int.Parse(parts[5].Trim());
            using (TcpClient data = Open(host, port))
            {
                Send(command, 150, 125);
                using (SslStream stream = Secure(data))
                using (MemoryStream all = new MemoryStream())
                {
                    byte[] buffer = new byte[81920];
                    int count;
                    while ((count = stream.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        all.Write(buffer, 0, count);
                        if (all.Length > limit) throw new IOException("The print's file is too large to read.");
                    }
                    data.Close();
                    Expect(226, 250);
                    return all.ToArray();
                }
            }
        }

        public List<string> Names(string folder)
        {
            List<string> names = new List<string>();
            try
            {
                string text = Encoding.UTF8.GetString(Transfer("NLST " + folder, 1 << 20));
                foreach (string raw in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string name = raw.Trim();
                    int slash = name.LastIndexOf('/');
                    names.Add(slash >= 0 ? name.Substring(slash + 1) : name);
                }
            }
            catch (IOException)
            {
                // A folder this printer does not have.
            }
            return names;
        }

        public byte[] Get(string path)
        {
            return Transfer("RETR " + path, 400 << 20);
        }

        /** Writes a file to the printer's storage, reporting progress from 0 to 1. */
        public void Put(string path, Stream source, Action<double> progress)
        {
            string pasv = Send("PASV", 227);
            int open = pasv.IndexOf('('), close = pasv.IndexOf(')');
            string[] parts = pasv.Substring(open + 1, close - open - 1).Split(',');
            int port = int.Parse(parts[4].Trim()) * 256 + int.Parse(parts[5].Trim());
            using (TcpClient data = Open(host, port))
            {
                Send("STOR " + path, 150, 125);
                using (SslStream stream = Secure(data))
                {
                    byte[] buffer = new byte[65536];
                    long sent = 0, total = Math.Max(1, source.Length);
                    int count;
                    while ((count = source.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        stream.Write(buffer, 0, count);
                        sent += count;
                        if (progress != null) progress((double)sent / total);
                    }
                    stream.Flush();
                    try { stream.ShutdownAsync().Wait(5000); } catch { }
                }
                data.Close();
            }
            Expect(226, 250);
        }

        public void Dispose()
        {
            try { Write("QUIT"); } catch { }
            try { ssl.Dispose(); } catch { }
            try { control.Close(); } catch { }
        }
    }

    static class JobReader
    {
        public const string Start = "HueJob swap sheet:";
        public const string End = "End of the HueJob swap sheet.";
        /** The colour bands HueJob writes after the sheet; read with it and split off by the link. */
        public const string BandsStart = "HueJob colour bands:";
        public const string BandsEnd = "End of the HueJob colour bands.";
        /** Put after the sheet by the helper: the slicer's minutes left at the start of each layer. */
        public const string LayerMinutesStart = "HueJob layer minutes:";

        /**
         * The swap sheet of the print the printer names, or null when no file of it on
         * the printer has one; `looked` says which files were read. The printer names
         * the print by its plate name, which another print may share, so every copy in
         * every folder is read and the first one with a sheet wins.
         */
        public static List<string> Read(PrinterSettings printer, string task, string file, out string looked)
        {
            List<string> wanted = new List<string>();
            List<string> folders = new List<string>();
            string path = (file ?? "").Replace('\\', '/').Trim();
            // The path the printer reports, without the storage's own mount point.
            foreach (string mount in new[] { "/mnt/sdcard", "/sdcard", "sdcard" })
                if (path.StartsWith(mount, StringComparison.OrdinalIgnoreCase)) path = path.Substring(mount.Length);
            int slash = path.LastIndexOf('/');
            string fileName = slash >= 0 ? path.Substring(slash + 1) : path;
            if (slash > 0) folders.Add(path.Substring(0, slash));
            if (fileName.EndsWith(".3mf", StringComparison.OrdinalIgnoreCase) || fileName.EndsWith(".gcode", StringComparison.OrdinalIgnoreCase))
                wanted.Add(fileName);
            if (!string.IsNullOrEmpty(task))
            {
                wanted.Add(task + ".gcode.3mf");
                wanted.Add(task + ".3mf");
                wanted.Add(task + ".gcode");
            }
            foreach (string folder in new[] { "/", "/cache", "/model" })
                if (!folders.Exists(delegate (string f) { return string.Equals(f, folder, StringComparison.OrdinalIgnoreCase); })) folders.Add(folder);
            List<string> read = new List<string>();
            using (Ftps ftps = new Ftps(printer.Ip, printer.AccessCode))
            {
                foreach (string folder in folders)
                {
                    List<string> names = ftps.Names(folder);
                    foreach (string name in wanted)
                    {
                        string found = names.Find(delegate (string n) { return string.Equals(n, name, StringComparison.OrdinalIgnoreCase); });
                        if (found == null) continue;
                        string full = (folder.EndsWith("/") ? folder : folder + "/") + found;
                        if (read.Contains(full)) continue;
                        read.Add(full);
                        List<string> sheet = SheetIn(ftps.Get(full));
                        if (sheet != null)
                        {
                            looked = "Read from " + full + " on the printer.";
                            return sheet;
                        }
                    }
                }
            }
            if (read.Count == 0)
                throw new FileNotFoundException("The print's file is not on the printer, so it cannot be read (looked for " +
                    string.Join(", ", wanted.ToArray()) + " in " + string.Join(", ", folders.ToArray()) + ").");
            looked = "No swap sheet in " + string.Join(", ", read.ToArray()) + ".";
            return null;
        }

        /** The sheet in a print file: a .gcode.3mf, or plain G-code. */
        public static List<string> SheetIn(byte[] bytes)
        {
            if (bytes.Length > 1 && bytes[0] == (byte)'P' && bytes[1] == (byte)'K')
            {
                using (ZipArchive zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read))
                {
                    foreach (ZipArchiveEntry entry in zip.Entries)
                    {
                        if (!entry.FullName.StartsWith("Metadata/plate_", StringComparison.OrdinalIgnoreCase) ||
                            !entry.FullName.EndsWith(".gcode", StringComparison.OrdinalIgnoreCase)) continue;
                        using (StreamReader reader = new StreamReader(entry.Open(), Encoding.UTF8))
                            return SheetInGcode(reader);
                    }
                }
                return null;
            }
            using (StreamReader reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8))
                return SheetInGcode(reader);
        }

        /** Bambu Studio copies the process notes into the settings at the top of the G-code. */
        static List<string> SheetInGcode(StreamReader reader)
        {
            const string key = "; process_notes = ";
            for (int i = 0; i < 4000; i++)
            {
                string line = reader.ReadLine();
                if (line == null) break;
                if (!line.StartsWith(key)) continue;
                string notes = Unescape(line.Substring(key.Length));
                int start = notes.IndexOf(Start), end = notes.IndexOf(End);
                if (start < 0 || end <= start) return null;
                List<string> sheet = new List<string>();
                foreach (string part in notes.Substring(start + Start.Length, end - start - Start.Length).Split('\n'))
                    sheet.Add(part.TrimEnd());
                while (sheet.Count > 0 && sheet[0].Length == 0) sheet.RemoveAt(0);
                while (sheet.Count > 0 && sheet[sheet.Count - 1].Length == 0) sheet.RemoveAt(sheet.Count - 1);
                string minutes = LayerMinutes(reader);
                if (minutes != null)
                {
                    sheet.Add(LayerMinutesStart);
                    sheet.Add(minutes);
                }
                int bandsAt = notes.IndexOf(BandsStart), bandsEnd = notes.IndexOf(BandsEnd);
                if (bandsAt >= 0 && bandsEnd > bandsAt)
                {
                    sheet.Add(BandsStart);
                    foreach (string part in notes.Substring(bandsAt + BandsStart.Length, bandsEnd - bandsAt - BandsStart.Length).Split('\n'))
                        if (part.Trim().Length > 0) sheet.Add(part.Trim());
                }
                return sheet;
            }
            return null;
        }

        /**
         * The slicer's minutes left at the start of each layer, from the G-code's progress
         * lines (M73 L marks a layer, M73 P R gives the minutes left), as numbers by layer
         * with -1 where none was given. Layers of a HueJob print differ a lot in time: the
         * full-size layers below take minutes each, small raised areas on top seconds.
         */
        static string LayerMinutes(StreamReader reader)
        {
            List<int> minutes = new List<int>();
            int pending = -1;
            string line;
            while ((line = reader.ReadLine()) != null)
            {
                if (!line.StartsWith("M73 ")) continue;
                if (line.StartsWith("M73 L"))
                {
                    int layer;
                    if (int.TryParse(line.Substring(5).Trim(), out layer) && layer >= 0) pending = layer;
                    continue;
                }
                if (pending < 0) continue;
                int r = line.IndexOf(" R");
                int left;
                if (r < 0 || !int.TryParse(line.Substring(r + 2).Trim(), out left)) continue;
                while (minutes.Count <= pending) minutes.Add(-1);
                minutes[pending] = left;
                pending = -1;
            }
            if (minutes.Count < 2) return null;
            return string.Join(" ", minutes.ConvertAll(delegate (int m) { return m.ToString(); }).ToArray());
        }

        static string Unescape(string text)
        {
            StringBuilder plain = new StringBuilder(text.Length);
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '\\' && i + 1 < text.Length)
                {
                    char next = text[++i];
                    plain.Append(next == 'n' ? '\n' : next == 't' ? '\t' : next == 'r' ? '\r' : next);
                }
                else plain.Append(c);
            }
            return plain.ToString();
        }
    }


    // ---- The alarm on this PC ------------------------------------------------------------

    class PrinterView
    {
        public string Id, Name, State, File, SheetError, SheetSource = "";
        public bool Connected;
        public int Layer, TotalLayers, RemainingMin, Stage, Percent;
        /** The nozzle's temperature and target, °C; -1 when the printer has not said. */
        public int Nozzle = -1, NozzleTarget = -1;
        /** The printer's print_error, 0 when none; -1 when it has not said. */
        public int Error = -1;
        public List<string> Hms = new List<string>();
        /** Counts prints started while the helper watched. */
        public int Run;
        public SwapSheet Sheet;
        public List<ColourBand> Bands = new List<ColourBand>();
        public List<AmsUnitView> Ams = new List<AmsUnitView>();
    }

    /** One run of layers printed in one spool, as HueJob lists them after the swap sheet. */
    class ColourBand
    {
        public int FirstLayer, LastLayer, Slot;
        public string Name = "";
        /** #RRGGBB, or "" when the line gives none. */
        public string Colour = "";

        static readonly System.Text.RegularExpressions.Regex Line =
            new System.Text.RegularExpressions.Regex(@"^Layers (\d+)-(\d+) \(([\d.]+)-([\d.]+) mm\), slot (\d+): (.+)$");
        static readonly System.Text.RegularExpressions.Regex Code =
            new System.Text.RegularExpressions.Regex(@"\((#[0-9A-Fa-f]{6})\)\s*$");

        public static List<ColourBand> Parse(List<string> lines)
        {
            List<ColourBand> bands = new List<ColourBand>();
            foreach (string raw in lines)
            {
                System.Text.RegularExpressions.Match m = Line.Match(raw.Trim());
                if (!m.Success) continue;
                ColourBand band = new ColourBand();
                band.FirstLayer = int.Parse(m.Groups[1].Value);
                band.LastLayer = int.Parse(m.Groups[2].Value);
                band.Slot = int.Parse(m.Groups[5].Value);
                band.Name = m.Groups[6].Value.Trim();
                System.Text.RegularExpressions.Match c = Code.Match(band.Name);
                band.Colour = c.Success ? c.Groups[1].Value.ToUpperInvariant() : "";
                bands.Add(band);
            }
            return bands;
        }
    }

    // ---- The AMS against the swap sheet ----------------------------------------------------

    class AmsTrayView
    {
        /** As the swap sheet numbers slots: AMS 1 is 1 to 4, AMS 2 is 5 to 8. */
        public int Slot, Unit, Tray;
        public bool Empty, Tagged;
        public string Type = "", Name = "", Colour = "";
        /** Bambu filament id, such as "GFA00" for PLA Basic, when the printer says. */
        public string Idx = "";
        /**
         * The AMS's own word for the slot, as seen on an X1: 8 empty, 9 a spool in that it has not read
         * (after a swap it keeps the old spool's details), 10 pulled out, 11 read, 15 reading; -1 unknown.
         */
        public int State = -1;
        /** Filament in the slot's feeder: 1 yes, 0 no, -1 when the printer has not said. */
        public int Present = -1;
        /** The AMS is reading this slot's tag. */
        public bool Reading;
        /** Percent of filament left on a tagged Bambu spool, as the AMS estimates it; -1 when unknown. */
        public int Remain = -1;
        /** The slot the printer is feeding from now (the AMS's tray_now). */
        public bool Loaded;
    }

    class AmsUnitView
    {
        public int Unit;
        public List<AmsTrayView> Trays = new List<AmsTrayView>();
    }

    class SpoolWant
    {
        public int Slot;
        public string Name = "";
        /** #RRGGBB, or "" when the sheet gives none. */
        public string Colour = "";
    }

    class SlotRow
    {
        public SpoolWant Want;
        public AmsTrayView Have;
        public bool Ok;
        public string Problem = "";
        /** This slot changes spool at the pause being checked. */
        public bool Swap;
        /** Counted as swapped though the printer still shows the old spool: seen pulled out and refilled, or confirmed. */
        public bool Swapped;
        /**
         * What the slot holds from a swap the printer has not read, wanted here or not; null when
         * the printer's own report for the slot stands.
         */
        public SpoolWant Held;
        /** Held because someone said so ("These rolls are loaded"), not from a swap. */
        public bool Told;
        /** Wrong by the printer's report, with filament in: it can be set to the wanted roll by hand. */
        public bool CanTell;
    }

    /**
     * A slot swapped during a pause, or set by hand because the AMS has not read its
     * roll. The AMS does not read a spool's tag while the printer is paused, so the
     * printer goes on reporting the old spool (or none). The mark stands for as long
     * as the printer reports that same thing for the slot.
     */
    class SwapMark
    {
        public SpoolWant Want;
        public string StaleColour = "";
        public string StaleIdx = "";
        /** The printer showed no spool at all: filament in the slot that the AMS has not read. */
        public bool StaleEmpty;
        /**
         * "seen" when the feeder sensor saw the spool go out and come back, "confirmed" when someone
         * confirmed the swap, "told" when someone said the wanted roll is in.
         */
        public string How = "";
    }

    class AmsCheckResult
    {
        /** "start" before printing, "pause" at a pause (after its swap), "printing" between pauses. */
        public string Phase = "";
        public int Pause;
        public List<SlotRow> Rows = new List<SlotRow>();
        public bool Ok;
        /** A slot that does not match has filament in, so "These rolls are loaded" can settle it. */
        public bool CanTell { get { return Rows.Exists(delegate (SlotRow row) { return row.CanTell; }); } }
    }

    /**
     * Names the spool in a slot the way it is sold, "PLA Basic - Pink", the same way
     * the Printer panel does (src/lib/spoolNames.ts). The printer reports a filament
     * id, product and colour code, never the colour's name; Bambu's catalogue
     * (colours.json) gives it. A colour set by hand takes the nearest one in its line.
     */
    static class SpoolNames
    {
        public const int NearColour = 40;

        class Line
        {
            public string FilaId = "", Name = "", Type = "";
            public List<string[]> Colours = new List<string[]>();
        }

        static readonly List<Line> lines = new List<Line>();

        static SpoolNames()
        {
            try
            {
                using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("colours.json"))
                using (StreamReader reader = new StreamReader(stream, Encoding.UTF8))
                {
                    object[] all = new JavaScriptSerializer().DeserializeObject(reader.ReadToEnd()) as object[];
                    foreach (object item in all)
                    {
                        Dictionary<string, object> entry = (Dictionary<string, object>)item;
                        Line line = new Line();
                        line.FilaId = Convert.ToString(entry["filaId"]);
                        line.Name = Convert.ToString(entry["line"]);
                        line.Type = Convert.ToString(entry["type"]);
                        foreach (object c in (object[])entry["colours"])
                        {
                            object[] colour = (object[])c;
                            line.Colours.Add(new string[] { Convert.ToString(colour[0]), Convert.ToString(colour[1]), Convert.ToString(colour[2]) });
                        }
                        lines.Add(line);
                    }
                }
            }
            catch
            {
                // Without the table spools are named by product and colour code.
            }
        }

        static double Gap(string a, string b)
        {
            Color x = ColorTranslator.FromHtml(a);
            Color y = ColorTranslator.FromHtml(b);
            int dr = x.R - y.R, dg = x.G - y.G, db = x.B - y.B;
            return Math.Sqrt(dr * dr + dg * dg + db * db);
        }

        /** The product line and colour name of a slot's spool; near is true for a hand-set colour's nearest name. */
        public static void Name(AmsTrayView tray, out string line, out string colour, out bool near)
        {
            List<Line> found = lines.FindAll(delegate (Line l) { return tray.Idx.Length > 0 && string.Equals(l.FilaId, tray.Idx, StringComparison.OrdinalIgnoreCase); });
            if (found.Count == 0 && tray.Name.Length > 0)
                found = lines.FindAll(delegate (Line l) { return string.Equals(l.Name, tray.Name, StringComparison.OrdinalIgnoreCase); });
            line = found.Count > 0 ? found[0].Name : tray.Name.Length > 0 ? tray.Name : tray.Type.Length > 0 ? tray.Type : "Unknown";
            near = false;
            if (tray.Colour.Length != 7)
            {
                colour = "no colour";
                return;
            }
            string best = null;
            double bestGap = double.MaxValue;
            foreach (Line l in found)
            {
                foreach (string[] c in l.Colours)
                {
                    if (string.Equals(c[1], tray.Colour, StringComparison.OrdinalIgnoreCase) ||
                        (c[2].Length > 0 && string.Equals(c[2], tray.Colour, StringComparison.OrdinalIgnoreCase)))
                    {
                        colour = c[0];
                        return;
                    }
                    double gap = Gap(c[1], tray.Colour);
                    if (gap < bestGap)
                    {
                        bestGap = gap;
                        best = c[0];
                    }
                }
            }
            if (best != null && bestGap <= NearColour)
            {
                colour = best;
                near = true;
                return;
            }
            colour = tray.Colour;
        }

        /** "PLA Basic - Pink", with "about" when the colour was set by hand and is only near one. */
        public static string Label(AmsTrayView tray)
        {
            string line, colour;
            bool near;
            Name(tray, out line, out colour, out near);
            return line + " - " + (near ? "about " + colour : colour);
        }

        static readonly System.Text.RegularExpressions.Regex Code =
            new System.Text.RegularExpressions.Regex(@"\s*\(#[0-9A-Fa-f]{6}\)");
        static readonly System.Text.RegularExpressions.Regex Maker =
            new System.Text.RegularExpressions.Regex(@"\bBambu (?=(PLA|PETG|ABS|ASA|TPU|PA|PC|PVA|Support)\b)");

        /** A swap-sheet line as people read it: no colour codes, "PLA Basic" rather than "Bambu PLA Basic". */
        public static string Plain(string text)
        {
            return Maker.Replace(Code.Replace(text, ""), "");
        }
    }

    /**
     * The AMS against the swap sheet, the same way the Printer panel checks it
     * (src/lib/amsCheck.ts): what each slot should hold before printing and after
     * each pause, against what the printer reports.
     */
    static class AmsCheck
    {
        /** Colours this close (distance in RGB) count as the same spool colour. */
        public const int SameColour = 48;
        static readonly System.Text.RegularExpressions.Regex SlotLine =
            new System.Text.RegularExpressions.Regex(@"^Slot (\d+): (.+)$");
        static readonly System.Text.RegularExpressions.Regex SpoolText =
            new System.Text.RegularExpressions.Regex(@"^(.*?)\s*\((#[0-9A-Fa-f]{6})\)\s*$");

        public static string HexColour(string raw)
        {
            string text = (raw ?? "").Trim().TrimStart('#');
            if ((text.Length != 6 && text.Length != 8) || !System.Text.RegularExpressions.Regex.IsMatch(text, "^[0-9A-Fa-f]+$")) return "";
            return "#" + text.Substring(0, 6).ToUpperInvariant();
        }

        static SpoolWant Spool(int slot, string text)
        {
            SpoolWant spool = new SpoolWant();
            spool.Slot = slot;
            System.Text.RegularExpressions.Match match = SpoolText.Match(text.Trim());
            spool.Name = SpoolNames.Plain(match.Success ? match.Groups[1].Value.Trim() : text.Trim());
            spool.Colour = match.Success ? match.Groups[2].Value.ToUpperInvariant() : "";
            return spool;
        }

        /** What each slot should hold once `done` pauses have been swapped. */
        public static List<SpoolWant> Wanted(SwapSheet sheet, int done)
        {
            SortedDictionary<int, SpoolWant> wanted = new SortedDictionary<int, SpoolWant>();
            foreach (string line in sheet.Load)
            {
                System.Text.RegularExpressions.Match match = SlotLine.Match(line.Trim());
                if (match.Success) wanted[int.Parse(match.Groups[1].Value)] = Spool(int.Parse(match.Groups[1].Value), match.Groups[2].Value);
            }
            for (int i = 0; i < Math.Min(done, sheet.Pauses.Count); i++)
            {
                foreach (string line in sheet.Pauses[i].Lines)
                {
                    System.Text.RegularExpressions.Match match = SlotLine.Match(line.Trim());
                    if (!match.Success) continue;
                    string text = match.Groups[2].Value;
                    int arrow = text.LastIndexOf(" -> ");
                    if (arrow < 0) continue;
                    int slot = int.Parse(match.Groups[1].Value);
                    wanted[slot] = Spool(slot, text.Substring(arrow + 4));
                }
            }
            return new List<SpoolWant>(wanted.Values);
        }

        public static bool SameSpoolColour(string a, string b)
        {
            if (a.Length != 7 || b.Length != 7) return false;
            Color x = ColorTranslator.FromHtml(a);
            Color y = ColorTranslator.FromHtml(b);
            int dr = x.R - y.R, dg = x.G - y.G, db = x.B - y.B;
            return Math.Sqrt(dr * dr + dg * dg + db * db) <= SameColour;
        }

        /** What a tray holds, in a few words. */
        public static string TrayLabel(AmsTrayView tray)
        {
            if (tray == null) return "no such slot";
            if (tray.Empty) return tray.Present == 1 ? "filament the AMS has not read" : "empty";
            return SpoolNames.Label(tray);
        }

        /** Slots whose spool changes at a pause, with the spool they change to. */
        public static Dictionary<int, SpoolWant> SwapsAt(SwapSheet sheet, int pause)
        {
            Dictionary<int, SpoolWant> swaps = new Dictionary<int, SpoolWant>();
            if (sheet == null || pause < 1) return swaps;
            Dictionary<int, SpoolWant> before = new Dictionary<int, SpoolWant>();
            foreach (SpoolWant want in Wanted(sheet, pause - 1)) before[want.Slot] = want;
            foreach (SpoolWant want in Wanted(sheet, pause))
            {
                SpoolWant old;
                if (!before.TryGetValue(want.Slot, out old) || old.Colour != want.Colour || old.Name != want.Name) swaps[want.Slot] = want;
            }
            return swaps;
        }

        /** Whether a swap mark still stands for a slot: the printer still reports the old spool. */
        public static bool MarkStands(SwapMark mark, AmsTrayView have)
        {
            return mark != null && have != null && have.Empty == mark.StaleEmpty && have.Colour == mark.StaleColour && have.Idx == mark.StaleIdx;
        }

        /** Whether there is filament in a slot, read or not. */
        static bool HasFilament(AmsTrayView have)
        {
            return have != null && (have.Present == 1 || (have.Present < 0 && !have.Empty));
        }

        /** Whether a mark's spool is the one wanted. */
        public static bool SameSpool(SpoolWant want, SpoolWant marked)
        {
            return want.Colour.Length > 0 && marked.Colour.Length > 0
                ? SameSpoolColour(want.Colour, marked.Colour)
                : want.Name == marked.Name;
        }

        /** The check for where the printer is, or null when there is no sheet or nothing known of the AMS. */
        public static AmsCheckResult Run(PrinterView v, Dictionary<int, SwapMark> marks)
        {
            SwapSheet sheet = v.Sheet;
            List<AmsUnitView> ams = v.Ams;
            string state = v.State;
            int layer = v.Layer;
            if (sheet == null || ams == null || ams.Count == 0) return null;
            AmsCheckResult result = new AmsCheckResult();
            SwapPause here = PauseCodes.SwapAt(v);
            if (here != null)
            {
                result.Phase = "pause";
                result.Pause = here.Number;
            }
            else if (state == "PREPARE" || layer <= 1)
            {
                result.Phase = "start";
            }
            else
            {
                result.Phase = "printing";
                foreach (SwapPause pause in sheet.Pauses) if (layer >= pause.Layer) result.Pause++;
            }
            Dictionary<int, AmsTrayView> trays = new Dictionary<int, AmsTrayView>();
            foreach (AmsUnitView unit in ams) foreach (AmsTrayView tray in unit.Trays) trays[tray.Slot] = tray;
            result.Ok = true;
            Dictionary<int, SpoolWant> swaps = result.Phase == "pause" ? SwapsAt(sheet, result.Pause) : new Dictionary<int, SpoolWant>();
            foreach (SpoolWant want in Wanted(sheet, result.Pause))
            {
                SlotRow row = new SlotRow();
                row.Want = want;
                row.Swap = swaps.ContainsKey(want.Slot);
                trays.TryGetValue(want.Slot, out row.Have);
                SwapMark mark = null;
                if (marks != null) marks.TryGetValue(want.Slot, out mark);
                if (row.Have == null) row.Problem = "the AMS has no such slot";
                else if (row.Have.Present == 0) row.Problem = "no filament in the slot";
                else if (MarkStands(mark, row.Have))
                {
                    // The slot holds the marked spool, whichever one the sheet wants there now.
                    row.Held = mark.Want;
                    row.Told = mark.How == "told";
                    if (SameSpool(want, mark.Want)) row.Swapped = true;
                    else row.Problem = "it holds " + mark.Want.Name +
                        (row.Told ? " (set by you, the AMS has not read it)" : " (swapped in, the printer still shows the old spool)");
                }
                else if (row.Have.Empty && row.Have.Present == 1)
                    row.Problem = "it has filament the AMS has not read (re-read the slot on the printer)";
                else if (row.Have.Empty) row.Problem = "the slot is empty";
                else if (row.Have.Colour.Length == 0) row.Problem = "the printer does not say its colour";
                else if (want.Colour.Length > 0 && !SameSpoolColour(want.Colour, row.Have.Colour))
                    row.Problem = "it holds " + TrayLabel(row.Have);
                row.Ok = row.Problem.Length == 0;
                row.CanTell = !row.Ok && HasFilament(row.Have);
                if (!row.Ok) result.Ok = false;
                result.Rows.Add(row);
            }
            return result.Rows.Count > 0 ? result : null;
        }
    }

    /** What a sliced Bambu file (.gcode.3mf) holds: its plates, the filaments each uses, and its pictures. */
    class SlicedFile
    {
        public class Filament
        {
            public int Id;
            public string Colour = "", Type = "";
        }

        /** Plate number to the filaments it uses. */
        public readonly SortedDictionary<int, List<Filament>> Plates = new SortedDictionary<int, List<Filament>>();
        /** Plate number to the picture Bambu Studio saved of it. */
        public readonly Dictionary<int, byte[]> Pictures = new Dictionary<int, byte[]>();
        /** The number of filaments in the project, used or not. */
        public int FilamentCount;
        /** The printer the file was sliced for, as Bambu Studio names it. */
        public string PrinterModel = "";
        /** The build plate the file was sliced for, as the printer names it ("hot_plate"); "auto" when unknown. */
        public string BedType = "auto";
        /** The plate the file was sliced for, as Bambu Studio names it ("Textured PEI Plate"). */
        public string BedName = "";

        static string BedTypeOf(string plate)
        {
            switch ((plate ?? "").Trim())
            {
                case "Cool Plate": return "cool_plate";
                case "Cool Plate (SuperTack)": case "Supertack Plate": return "supertack_plate";
                case "Engineering Plate": return "eng_plate";
                case "High Temp Plate": case "Smooth PEI Plate / High Temp Plate": return "hot_plate";
                case "Textured PEI Plate": return "textured_plate";
                case "Textured Cool Plate": return "textured_cool_plate";
                default: return "auto";
            }
        }

        static string Attr(string tag, string name)
        {
            System.Text.RegularExpressions.Match m = System.Text.RegularExpressions.Regex.Match(tag, "\\b" + name + "=\"([^\"]*)\"");
            return m.Success ? m.Groups[1].Value : "";
        }

        static string Text(ZipArchiveEntry entry)
        {
            using (StreamReader reader = new StreamReader(entry.Open(), Encoding.UTF8)) return reader.ReadToEnd();
        }

        public static SlicedFile Read(string path)
        {
            SlicedFile sliced = new SlicedFile();
            using (FileStream file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (ZipArchive zip = new ZipArchive(file, ZipArchiveMode.Read))
            {
                foreach (ZipArchiveEntry entry in zip.Entries)
                {
                    System.Text.RegularExpressions.Match m = System.Text.RegularExpressions.Regex.Match(entry.FullName, "^Metadata/plate_(\\d+)\\.gcode$");
                    if (m.Success) sliced.Plates[int.Parse(m.Groups[1].Value)] = new List<Filament>();
                }
                foreach (int plate in new List<int>(sliced.Plates.Keys))
                {
                    ZipArchiveEntry picture = zip.GetEntry("Metadata/plate_" + plate + ".png");
                    if (picture == null || picture.Length > (8 << 20)) continue;
                    using (Stream s = picture.Open())
                    using (MemoryStream copy = new MemoryStream())
                    {
                        s.CopyTo(copy);
                        sliced.Pictures[plate] = copy.ToArray();
                    }
                }
                ZipArchiveEntry info = zip.GetEntry("Metadata/slice_info.config");
                if (info != null)
                {
                    string text = Text(info);
                    foreach (System.Text.RegularExpressions.Match plate in System.Text.RegularExpressions.Regex.Matches(text, "<plate>(.*?)</plate>", System.Text.RegularExpressions.RegexOptions.Singleline))
                    {
                        System.Text.RegularExpressions.Match index = System.Text.RegularExpressions.Regex.Match(plate.Value, "key=\"index\"\\s+value=\"(\\d+)\"");
                        if (!index.Success) continue;
                        List<Filament> used = new List<Filament>();
                        foreach (System.Text.RegularExpressions.Match tag in System.Text.RegularExpressions.Regex.Matches(plate.Value, "<filament\\b[^>]*>"))
                        {
                            int id;
                            if (!int.TryParse(Attr(tag.Value, "id"), out id) || id < 1) continue;
                            Filament f = new Filament();
                            f.Id = id;
                            f.Colour = AmsCheck.HexColour(Attr(tag.Value, "color"));
                            f.Type = Attr(tag.Value, "type");
                            used.Add(f);
                        }
                        sliced.Plates[int.Parse(index.Groups[1].Value)] = used;
                        System.Text.RegularExpressions.Match model = System.Text.RegularExpressions.Regex.Match(plate.Value, "key=\"printer_model_id\"\\s+value=\"([^\"]*)\"");
                        if (model.Success && sliced.PrinterModel.Length == 0) sliced.PrinterModel = model.Groups[1].Value;
                    }
                }
                ZipArchiveEntry project = zip.GetEntry("Metadata/project_settings.config");
                if (project != null)
                {
                    try
                    {
                        Dictionary<string, object> settings = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.DeserializeObject(Text(project)) as Dictionary<string, object>;
                        object colours;
                        if (settings != null && settings.TryGetValue("filament_colour", out colours) && colours is object[])
                            sliced.FilamentCount = ((object[])colours).Length;
                        object bed;
                        if (settings != null && settings.TryGetValue("curr_bed_type", out bed)) { sliced.BedName = Convert.ToString(bed); sliced.BedType = BedTypeOf(sliced.BedName); }
                    }
                    catch { }
                }
            }
            foreach (List<Filament> used in sliced.Plates.Values)
                foreach (Filament f in used) sliced.FilamentCount = Math.Max(sliced.FilamentCount, f.Id);
            return sliced;
        }
    }

    /** What to send: chosen in PrintFileDialog. */
    class PrintChoice
    {
        public PrinterSettings Printer;
        public int Plate = 1;
        public int[] Mapping;
        public bool LevelBed, Timelapse, FlowCali, LayerInspect;
        public string BedType = "auto";
        /** The file being sent, and the HueJob swap sheet in it (null when it has none). */
        public string Path = "";
        public List<string> Sheet;
    }

    /**
     * Picks the printer, the plate, the AMS slot for each filament, and the print's options,
     * showing the plate's picture, before a sliced file is sent.
     */
    class PrintFileDialog : Form
    {
        readonly SlicedFile sliced;
        readonly List<PrinterSettings> printers;
        readonly Func<PrinterSettings, PrinterView> viewOf;
        readonly ComboBox printerBox = new ComboBox();
        readonly ComboBox plates = new ComboBox();
        readonly PictureBox picture = new PictureBox();
        readonly Panel rows = new Panel();
        readonly CheckBox level = new CheckBox();
        readonly CheckBox timelapse = new CheckBox();
        readonly CheckBox flow = new CheckBox();
        readonly CheckBox inspect = new CheckBox();
        readonly Label note = new Label();
        readonly Button ok = Theme.MakeButton("Print", true);
        readonly List<KeyValuePair<SlicedFile.Filament, ComboBox>> choices = new List<KeyValuePair<SlicedFile.Filament, ComboBox>>();
        List<AmsTrayView> trays = new List<AmsTrayView>();

        public PrintChoice Choice { get; private set; }

        public PrintFileDialog(string fileName, SlicedFile file, List<PrinterSettings> printers, PrinterSettings chosen,
            Func<PrinterSettings, PrinterView> viewOf, Settings settings)
        {
            sliced = file;
            this.printers = printers;
            this.viewOf = viewOf;
            Text = "Print " + fileName;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            BackColor = Theme.Bg;
            ForeColor = Theme.Fg;
            Font = Theme.Mono;
            ClientSize = new Size(640, 430);

            picture.SetBounds(16, 16, 180, 180);
            picture.SizeMode = PictureBoxSizeMode.Zoom;
            picture.BackColor = Theme.Raised;
            Controls.Add(picture);
            Label name = new Label();
            name.Text = fileName;
            name.Font = Theme.MonoBold;
            name.AutoEllipsis = true;
            name.SetBounds(16, 202, 180, 36);
            Controls.Add(name);
            if (sliced.BedName.Length > 0)
            {
                // The printer stops at the start when its plate is not the one the file was sliced for.
                Label bed = new Label();
                bed.Text = "Sliced for the " + sliced.BedName + ". Check that plate is on.";
                bed.ForeColor = Theme.Dim;
                bed.Font = Theme.Small;
                bed.SetBounds(16, 240, 180, 44);
                Controls.Add(bed);
            }

            int x = 212, w = ClientSize.Width - x - 16;
            AddLabel("Printer", x, 16);
            Theme.Combo(printerBox);
            printerBox.DropDownStyle = ComboBoxStyle.DropDownList;
            printerBox.SetBounds(x + 80, 12, w - 80, 24);
            foreach (PrinterSettings p in printers) printerBox.Items.Add(p.Name);
            Controls.Add(printerBox);
            AddLabel("Plate", x, 48);
            Theme.Combo(plates);
            plates.DropDownStyle = ComboBoxStyle.DropDownList;
            plates.SetBounds(x + 80, 44, w - 80, 24);
            foreach (int n in sliced.Plates.Keys) plates.Items.Add("Plate " + n);
            Controls.Add(plates);
            rows.SetBounds(x, 80, w, 170);
            rows.AutoScroll = true;
            Controls.Add(rows);
            note.ForeColor = Theme.Warn;
            note.Font = Theme.Small;
            note.SetBounds(x, 254, w, 30);
            Controls.Add(note);

            int y = 290;
            Option(level, "Level the bed first", settings.PrintLevelBed, 16, y);
            Option(timelapse, "Timelapse", settings.PrintTimelapse, 330, y);
            Option(flow, "Flow dynamics calibration", settings.PrintFlowCali, 16, y + 28);
            Option(inspect, "First-layer inspection", settings.PrintLayerInspect, 330, y + 28);

            Button cancel = Theme.MakeButton("Not now", false);
            ok.SetBounds(ClientSize.Width - 16 - 110, ClientSize.Height - 16 - 32, 110, 32);
            cancel.SetBounds(ok.Left - 8 - 110, ok.Top, 110, 32);
            cancel.DialogResult = DialogResult.Cancel;
            CancelButton = cancel;
            ok.Click += delegate
            {
                PrinterSettings printer = printerBox.SelectedIndex >= 0 ? printers[printerBox.SelectedIndex] : null;
                if (printer == null) { MessageBox.Show(this, "Pick a printer.", Text); return; }
                int[] map = new int[Math.Max(1, sliced.FilamentCount)];
                for (int i = 0; i < map.Length; i++) map[i] = -1;
                foreach (KeyValuePair<SlicedFile.Filament, ComboBox> choice in choices)
                {
                    if (choice.Value.SelectedIndex < 0 || choice.Value.SelectedIndex >= trays.Count) { MessageBox.Show(this, "Pick a slot for every filament.", Text); return; }
                    AmsTrayView tray = trays[choice.Value.SelectedIndex];
                    if (choice.Key.Id - 1 < map.Length) map[choice.Key.Id - 1] = tray.Unit * 4 + tray.Tray;
                }
                PrintChoice c = new PrintChoice();
                c.Printer = printer;
                c.Plate = PlateNumber();
                c.Mapping = map;
                c.BedType = sliced.BedType;
                c.LevelBed = level.Checked;
                c.Timelapse = timelapse.Checked;
                c.FlowCali = flow.Checked;
                c.LayerInspect = inspect.Checked;
                settings.PrintLevelBed = c.LevelBed;
                settings.PrintTimelapse = c.Timelapse;
                settings.PrintFlowCali = c.FlowCali;
                settings.PrintLayerInspect = c.LayerInspect;
                Choice = c;
                DialogResult = DialogResult.OK;
                Close();
            };
            Controls.Add(ok);
            Controls.Add(cancel);
            printerBox.SelectedIndexChanged += delegate { ShowRows(); };
            plates.SelectedIndexChanged += delegate { ShowPicture(); ShowRows(); };
            int start = chosen == null ? -1 : printers.IndexOf(chosen);
            if (start < 0 && printers.Count > 0) start = 0;
            if (start >= 0) printerBox.SelectedIndex = start;
            if (plates.Items.Count > 0) plates.SelectedIndex = 0;
        }

        void AddLabel(string text, int x, int y)
        {
            Label label = new Label();
            label.Text = text;
            label.SetBounds(x, y, 78, 20);
            Controls.Add(label);
        }

        void Option(CheckBox box, string text, bool on, int x, int y)
        {
            box.Text = text;
            box.Checked = on;
            box.ForeColor = Theme.Fg;
            box.SetBounds(x, y, 300, 24);
            Controls.Add(box);
        }

        int PlateNumber()
        {
            int i = 0;
            foreach (int n in sliced.Plates.Keys) if (i++ == plates.SelectedIndex) return n;
            return 1;
        }

        void ShowPicture()
        {
            Image old = picture.Image;
            picture.Image = null;
            if (old != null) old.Dispose();
            byte[] bytes;
            if (!sliced.Pictures.TryGetValue(PlateNumber(), out bytes)) return;
            try { picture.Image = Image.FromStream(new MemoryStream(bytes)); } catch { }
        }

        void ShowRows()
        {
            rows.Controls.Clear();
            choices.Clear();
            trays = new List<AmsTrayView>();
            note.Text = "";
            ok.Enabled = true;
            PrinterSettings printer = printerBox.SelectedIndex >= 0 ? printers[printerBox.SelectedIndex] : null;
            PrinterView v = printer == null ? null : viewOf(printer);
            if (v == null || !v.Connected)
            {
                note.Text = "The helper is not connected to this printer.";
                ok.Enabled = false;
                return;
            }
            if (v.State == "RUNNING" || v.State == "PAUSE" || v.State == "PREPARE")
            {
                note.Text = "This printer is printing. Wait for it to finish.";
                ok.Enabled = false;
            }
            foreach (AmsUnitView unit in v.Ams) foreach (AmsTrayView tray in unit.Trays) trays.Add(tray);
            if (plates.SelectedIndex < 0) return;
            List<SlicedFile.Filament> used = new List<SlicedFile.Filament>(sliced.Plates[PlateNumber()]);
            if (used.Count == 0)
            {
                // A file without filament details: filament n prints from slot n.
                for (int id = 1; id <= Math.Max(1, Math.Min(sliced.FilamentCount, trays.Count)); id++)
                {
                    SlicedFile.Filament f = new SlicedFile.Filament();
                    f.Id = id;
                    used.Add(f);
                }
            }
            int y = 0;
            foreach (SlicedFile.Filament f in used)
            {
                Label word = new Label();
                word.Text = "Filament " + f.Id + (f.Type.Length > 0 ? " " + f.Type : "");
                word.SetBounds(0, y + 4, 110, 20);
                rows.Controls.Add(word);
                Panel swatch = new Panel();
                swatch.SetBounds(112, y + 4, 16, 16);
                try { swatch.BackColor = f.Colour.Length == 7 ? ColorTranslator.FromHtml(f.Colour) : Theme.Raised; } catch { swatch.BackColor = Theme.Raised; }
                rows.Controls.Add(swatch);
                ComboBox slot = new ComboBox();
                Theme.Combo(slot);
                slot.DropDownStyle = ComboBoxStyle.DropDownList;
                slot.SetBounds(136, y, rows.Width - 160, 24);
                int best = -1;
                for (int i = 0; i < trays.Count; i++)
                {
                    AmsTrayView t = trays[i];
                    slot.Items.Add("Slot " + t.Slot + ": " + AmsCheck.TrayLabel(t));
                    bool same = !t.Empty && f.Colour.Length > 0 && AmsCheck.SameSpoolColour(f.Colour, t.Colour);
                    if (same && (best < 0 || t.Slot == f.Id)) best = i;
                }
                if (best < 0) best = trays.FindIndex(t => t.Slot == f.Id);
                if (best >= 0) slot.SelectedIndex = best;
                rows.Controls.Add(slot);
                choices.Add(new KeyValuePair<SlicedFile.Filament, ComboBox>(f, slot));
                y += 30;
            }
            if (trays.Count == 0)
            {
                note.Text = "The printer has not said what is in its AMS yet.";
                ok.Enabled = false;
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && picture.Image != null) picture.Image.Dispose();
            base.Dispose(disposing);
        }
    }

    /**
     * Keeps what each printer reports in files beside the settings, so a problem can be looked into
     * with every field the printer sent: printer-SERIAL.json holds the latest of every field (written
     * at most every two seconds) and printer-SERIAL.log every message as it came (kept under 2 MB).
     */
    static class RawReport
    {
        static readonly Dictionary<string, DateTime> written = new Dictionary<string, DateTime>();

        public static void Add(PrinterSettings printer, Dictionary<string, object> merged, Dictionary<string, object> fields, string message)
        {
            try
            {
                string folder = Path.GetDirectoryName(Settings.FilePath);
                string name = "printer-" + System.Text.RegularExpressions.Regex.Replace(printer.Serial ?? "unknown", "[^A-Za-z0-9]", "");
                Directory.CreateDirectory(folder);
                lock (written)
                {
                    Merge(merged, fields);
                    string log = Path.Combine(folder, name + ".log");
                    FileInfo info = new FileInfo(log);
                    if (info.Exists && info.Length > 2 * 1024 * 1024)
                    {
                        string old = log + ".old";
                        if (File.Exists(old)) File.Delete(old);
                        File.Move(log, old);
                    }
                    File.AppendAllText(log, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "\t" + message.Replace("\r", "").Replace("\n", "") + Environment.NewLine, Encoding.UTF8);
                    DateTime last;
                    if (written.TryGetValue(name, out last) && (DateTime.Now - last).TotalSeconds < 2) return;
                    written[name] = DateTime.Now;
                    Dictionary<string, object> file = new Dictionary<string, object>();
                    file["saved"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                    file["printer"] = printer.Name;
                    file["print"] = merged;
                    JavaScriptSerializer json = new JavaScriptSerializer();
                    json.MaxJsonLength = int.MaxValue;
                    File.WriteAllText(Path.Combine(folder, name + ".json"), json.Serialize(file), Encoding.UTF8);
                }
            }
            catch { }
        }

        /** Copies a report into the merged one: objects merge key by key, AMS units and trays by their id. */
        static void Merge(Dictionary<string, object> into, Dictionary<string, object> from)
        {
            foreach (KeyValuePair<string, object> pair in from)
            {
                Dictionary<string, object> child = pair.Value as Dictionary<string, object>;
                object[] list = pair.Value as object[];
                object had;
                into.TryGetValue(pair.Key, out had);
                if (child != null && had is Dictionary<string, object>) Merge((Dictionary<string, object>)had, child);
                else if (child != null) { Dictionary<string, object> copy = new Dictionary<string, object>(); Merge(copy, child); into[pair.Key] = copy; }
                else if (list != null && had is object[] && list.Length > 0 && IdOf(list[0]) != null)
                {
                    List<object> items = new List<object>((object[])had);
                    foreach (object item in list)
                    {
                        string id = IdOf(item);
                        int at = items.FindIndex(x => IdOf(x) == id);
                        Dictionary<string, object> itemFields = item as Dictionary<string, object>;
                        if (at >= 0 && items[at] is Dictionary<string, object> && itemFields != null) Merge((Dictionary<string, object>)items[at], itemFields);
                        else if (at >= 0) items[at] = item;
                        else items.Add(item);
                    }
                    into[pair.Key] = items.ToArray();
                }
                else into[pair.Key] = pair.Value;
            }
        }

        static string IdOf(object item)
        {
            Dictionary<string, object> fields = item as Dictionary<string, object>;
            object id;
            return fields != null && fields.TryGetValue("id", out id) && id != null ? Convert.ToString(id) : null;
        }
    }

    /**
     * What the printer's codes mean, the same list as the Printer panel's (printWatch.ts).
     * Bambu publishes no full list; codes are added as prints show them. Every pause and
     * failure is written to pauses.log beside the settings, so new ones can be looked up.
     */
    /**
     * What Bambu's codes mean in Bambu's own words, from the lists Bambu Studio keeps on this
     * PC (one per printer model, newer ones downloaded into %APPDATA%\BambuStudio\hms).
     * Read once in the background; without Bambu Studio there are no words, only codes.
     */
    static class BambuErrors
    {
        static Dictionary<string, string> errors, health;
        static int started;

        public static void LoadSoon()
        {
            if (Interlocked.Exchange(ref started, 1) == 1) return;
            ThreadPool.QueueUserWorkItem(delegate { Load(); });
        }

        static void Load()
        {
            Dictionary<string, string> e = new Dictionary<string, string>();
            Dictionary<string, string> h = new Dictionary<string, string>();
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            List<KeyValuePair<long, Dictionary<string, object>>> lists = new List<KeyValuePair<long, Dictionary<string, object>>>();
            foreach (string folder in new string[] {
                Path.Combine(programs, @"Bambu Studio\resources\hms"),
                Path.Combine(appData, @"BambuStudio\hms\local"),
                Path.Combine(appData, @"BambuStudio\hms\cloud") })
            {
                try
                {
                    if (!Directory.Exists(folder)) continue;
                    foreach (string file in Directory.GetFiles(folder, "hms_en_*.json"))
                    {
                        try
                        {
                            Dictionary<string, object> all = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.DeserializeObject(File.ReadAllText(file, Encoding.UTF8)) as Dictionary<string, object>;
                            object data;
                            if (all == null || !all.TryGetValue("data", out data) || !(data is Dictionary<string, object>)) continue;
                            object ver;
                            long version = all.TryGetValue("ver", out ver) ? Convert.ToInt64(ver) : 0;
                            lists.Add(new KeyValuePair<long, Dictionary<string, object>>(version, (Dictionary<string, object>)data));
                        }
                        catch { }
                    }
                }
                catch { }
            }
            // The newest list wins where two say different things.
            lists.Sort(delegate (KeyValuePair<long, Dictionary<string, object>> a, KeyValuePair<long, Dictionary<string, object>> b) { return a.Key.CompareTo(b.Key); });
            foreach (KeyValuePair<long, Dictionary<string, object>> list in lists)
            {
                Add(e, list.Value, "device_error");
                Add(h, list.Value, "device_hms");
            }
            health = h;
            errors = e;
        }

        static void Add(Dictionary<string, string> into, Dictionary<string, object> data, string part)
        {
            object section, en;
            Dictionary<string, object> lang = data.TryGetValue(part, out section) ? section as Dictionary<string, object> : null;
            object[] entries = lang != null && lang.TryGetValue("en", out en) ? en as object[] : null;
            if (entries == null) return;
            foreach (object item in entries)
            {
                Dictionary<string, object> entry = item as Dictionary<string, object>;
                object code, intro;
                if (entry == null || !entry.TryGetValue("ecode", out code) || !entry.TryGetValue("intro", out intro)) continue;
                string text = Regex.Replace(Convert.ToString(intro) ?? "", @"\s+", " ").Trim();
                if (text.Length > 0) into[(Convert.ToString(code) ?? "").ToUpperInvariant()] = text;
            }
        }

        /** Bambu words one AMS's codes the same for every unit: name the unit (0701 is AMS B). */
        static string NameUnit(string text, int module)
        {
            if (text == null || (module & 0xFF00) != 0x0700 || (module & 0xFF) > 0x0F) return text;
            return new Regex(@"\b[Tt]he AMS\b(?! [ABCD]\b)").Replace(text, "AMS " + (char)('A' + (module & 0xFF)), 1);
        }

        /** A print_error in Bambu's words, or null. */
        public static string Error(int error)
        {
            Dictionary<string, string> known = errors;
            string text;
            if (known == null || error <= 0 || !known.TryGetValue(error.ToString("X8"), out text)) return null;
            return NameUnit(text, (error >> 16) & 0xFFFF);
        }

        /** A health message ("0700_2000_0002_0001") in Bambu's words, or null. */
        public static string Health(string code)
        {
            Dictionary<string, string> known = health;
            string key = (code ?? "").Replace("_", "").ToUpperInvariant();
            string text;
            if (known == null || key.Length != 16 || !known.TryGetValue(key, out text)) return null;
            return NameUnit(text, Convert.ToInt32(key.Substring(0, 4), 16));
        }
    }

    static class PauseCodes
    {
        public const string WikiUrl = "https://wiki.bambulab.com/en/hms/error-code";
        public static readonly string LogPath = Path.Combine(Path.GetDirectoryName(Settings.FilePath), "pauses.log");

        /** A print_error as Bambu's wiki writes it, "0700_8010"; "" for none. */
        public static string Hex(int error)
        {
            if (error <= 0) return "";
            return string.Format("{0:X4}_{1:X4}", (error >> 16) & 0xFFFF, error & 0xFFFF);
        }

        /** The pause a print file asks for (M400 U1), as an X1 Carbon reported it at a HueJob swap. */
        public static bool IsFilePause(int error)
        {
            return error == 0x03008013;
        }

        /** The pause a printer makes at the start when its camera cannot find the build plate's marker. */
        public static bool IsPlateMarker(int error)
        {
            return error == 0x03008006 || error == 0x0C008009;
        }

        /** A print stopped on purpose, from the printer, Bambu Studio or Handy. */
        public static bool IsCancel(int error)
        {
            return error == 0 || error == 0x0300400C;
        }

        /** Pauses the printer makes for a problem (stg_cur), never a swap. */
        public static bool IsProblemStage(int stage)
        {
            switch (stage)
            {
                case 6: case 17: case 20: case 21: case 23: case 26: case 27: case 32: case 34: case 35: return true;
                default: return false;
            }
        }

        /** What a print_error means, or null when it is none or not on the list. */
        public static string Describe(int error)
        {
            if (error <= 0) return null;
            if (IsFilePause(error)) return "a pause in the print file";
            if (error == 0x0300400C) return "the print was cancelled";
            string bambu = BambuErrors.Error(error);
            if (bambu != null)
                return IsPlateMarker(error) ? bambu + " On a plate without a marker, resume, or tick Carry on when there is no plate marker for this printer" : bambu;
            if (error == 0x03008006) return "the camera could not find the build plate's marker: on a plate without one, resume, or tick Carry on when there is no plate marker for this printer";
            int module = (error >> 16) & 0xFFFF, code = error & 0xFFFF;
            if ((module & 0xFF00) == 0x0700)
            {
                string unit = (module & 0xFF) == 0xFF ? "the AMS" : "AMS " + (char)('A' + (module & 0xFF));
                if (code == 0x8010) return unit + ": the assist motor is overloaded, a spool or its filament is stuck or tangled";
            }
            return null;
        }

        /** The printer's own reason for a pause or failure, in words, with its code. Null when it gives none. */
        public static string Reason(int error, int stage, List<string> hms)
        {
            string code = Hex(error);
            string words = Describe(error);
            if (words == null && !IsFilePause(error)) words = StageReason(stage);
            if (words != null) return code.Length > 0 && !IsFilePause(error) ? words + " (code " + code + ")" : words;
            if (code.Length > 0) return "printer code " + code + ", see Bambu's list of error codes";
            if (hms != null)
                foreach (string health in hms)
                {
                    string said = BambuErrors.Health(health);
                    if (said != null) return said + " (health message " + health + ")";
                }
            if (hms != null && hms.Count > 0) return "health message " + hms[0] + ", see Bambu's list of error codes";
            return null;
        }

        /** The same words as the Printer panel (pauseReason in printWatch.ts). */
        static string StageReason(int stage)
        {
            switch (stage)
            {
                case 5: return "a pause in the print file";
                case 6: return "the filament ran out";
                case 16: return "paused from the printer or the app";
                case 17: return "the front cover fell off";
                case 20: return "a nozzle temperature problem";
                case 21: return "a bed temperature problem";
                case 23: return "the toolhead lost steps";
                case 26: return "the AMS was lost";
                case 27: return "the heatbreak fan is too slow";
                case 30: return "a pause in the print file";
                case 32: return "filament wrapped round the nozzle";
                case 34: return "a problem with the first layer";
                case 35: return "a clogged nozzle";
                default: return null;
            }
        }

        /** The swap the printer stopped for, or null when this pause is not one (a problem, or no sheet). */
        public static SwapPause SwapAt(PrinterView v)
        {
            if (v == null || v.State != "PAUSE" || v.Sheet == null) return null;
            if (v.Error > 0 && !IsFilePause(v.Error)) return null;
            if (IsProblemStage(v.Stage)) return null;
            return v.Sheet.PauseAt(v.Layer);
        }

        public static void Log(string line)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogPath));
                FileInfo info = new FileInfo(LogPath);
                if (info.Exists && info.Length > 256 * 1024) File.Delete(LogPath);
                File.AppendAllText(LogPath, line + Environment.NewLine, Encoding.UTF8);
            }
            catch
            {
                // The log is a help, not a need.
            }
        }
    }

    /**
     * A per-printer timeline of what the AMS reported and what the helper made of it, so a
     * wrong colour can be traced afterwards: every slot change (spool, tag state, filament in
     * the feeder), the slot being fed, the print's state and layer, each line of the AMS check,
     * every slot counted as swapped and why, and every pause or resume the helper sent.
     * Written to history-<printer>.log beside the settings; only changes are written.
     */
    static class AmsHistory
    {
        const long MaxBytes = 3 * 1024 * 1024;
        static readonly Dictionary<string, Dictionary<string, string>> last = new Dictionary<string, Dictionary<string, string>>();
        static readonly object gate = new object();

        static string PathFor(string printerId)
        {
            string id = System.Text.RegularExpressions.Regex.Replace(printerId ?? "", "[^A-Za-z0-9_-]", "");
            return Path.Combine(Path.GetDirectoryName(Settings.FilePath), "history-" + (id.Length > 0 ? id : "printer") + ".log");
        }

        public static void Write(string printerId, string text)
        {
            lock (gate)
            {
                try
                {
                    string file = PathFor(printerId);
                    Directory.CreateDirectory(Path.GetDirectoryName(file));
                    FileInfo info = new FileInfo(file);
                    if (info.Exists && info.Length > MaxBytes)
                    {
                        string old = file + ".old";
                        if (File.Exists(old)) File.Delete(old);
                        File.Move(file, old);
                    }
                    File.AppendAllText(file, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "\t" + text + Environment.NewLine, Encoding.UTF8);
                }
                catch
                {
                    // The history is a help, not a need.
                }
            }
        }

        /** Writes what changed for this printer since the last call. */
        public static void Record(PrinterView v, GateState g)
        {
            if (v == null) return;
            Dictionary<string, string> now = new Dictionary<string, string>();
            if (!v.Connected)
            {
                now["link"] = "not connected";
            }
            else
            {
                now["link"] = "connected";
                now["print"] = "state " + (v.State.Length > 0 ? v.State : "?") + ", layer " + v.Layer + " of " + v.TotalLayers +
                    (v.Error > 0 ? ", error " + PauseCodes.Hex(v.Error) : "") + (v.File.Length > 0 ? ", " + v.File : "");
                string feeding = "none";
                foreach (AmsUnitView unit in v.Ams ?? new List<AmsUnitView>())
                    foreach (AmsTrayView tray in unit.Trays)
                    {
                        if (tray.Loaded) feeding = "slot " + tray.Slot + " (" + AmsCheck.TrayLabel(tray) + ")";
                        now["slot " + tray.Slot] = AmsCheck.TrayLabel(tray) +
                            (tray.Colour.Length > 0 ? " " + tray.Colour : "") + (tray.Idx.Length > 0 ? " " + tray.Idx : "") +
                            (tray.Tagged ? ", tagged" : ", no tag") +
                            ", AMS state " + tray.State + ", feeder " + (tray.Present == 1 ? "has filament" : tray.Present == 0 ? "empty" : "?") +
                            (tray.Reading ? ", reading tag" : "");
                    }
                now["feeding"] = feeding;
            }
            if (g != null)
            {
                if (g.Check != null)
                {
                    now["check"] = g.Check.Phase + (g.Check.Pause > 0 ? " " + g.Check.Pause : "") + ": " + (g.Check.Ok ? "every slot matches" : "does not match");
                    foreach (SlotRow row in g.Check.Rows)
                        now["check slot " + row.Want.Slot] = "wants " + row.Want.Name + (row.Want.Colour.Length > 0 ? " " + row.Want.Colour : "") + ": " +
                            (!row.Ok ? row.Problem : row.Told ? "set by hand (the AMS has not read it)" : row.Swapped ? "counted as swapped (the printer still shows the old spool)" : "OK");
                }
                foreach (KeyValuePair<int, SwapMark> mark in g.Marks)
                    now["swapped slot " + mark.Key] = "to " + mark.Value.Want.Name + ", " + mark.Value.How +
                        " (old spool " + mark.Value.StaleColour + " " + mark.Value.StaleIdx + ")";
                if (g.AutoIn >= 0) now["auto"] = "resuming by itself";
            }
            Dictionary<string, string> before;
            lock (gate)
            {
                if (!last.TryGetValue(v.Id, out before)) before = null;
                // A dropped link says nothing new about the AMS: keep what was last known.
                if (!v.Connected && before != null)
                    foreach (KeyValuePair<string, string> pair in before)
                        if (!now.ContainsKey(pair.Key)) now[pair.Key] = pair.Value;
                last[v.Id] = now;
            }
            List<string> lines = new List<string>();
            foreach (KeyValuePair<string, string> pair in now)
            {
                string was = null;
                if (before != null && before.TryGetValue(pair.Key, out was) && was == pair.Value) continue;
                lines.Add(pair.Key + ": " + pair.Value + (before != null && was != null ? "   (was: " + was + ")" : ""));
            }
            if (before != null)
                foreach (KeyValuePair<string, string> pair in before)
                    if (!now.ContainsKey(pair.Key)) lines.Add(pair.Key + ": gone   (was: " + pair.Value + ")");
            if (before == null) lines.Insert(0, "helper " + HelperVersion.Number + " watching " + v.Name);
            foreach (string line in lines) Write(v.Id, line);
        }
    }

    class SwapPause
    {
        public int Number;
        public int Layer;
        public List<string> Lines = new List<string>();
    }

    /** The swap sheet HueJob writes, read the same way the Printer panel reads it. */
    class SwapSheet
    {
        public List<string> Load = new List<string>();
        public List<SwapPause> Pauses = new List<SwapPause>();
        /** The slicer's minutes left at the start of each layer, -1 where unknown; null when the file gave none. */
        public int[] LayerMinutes;

        static readonly System.Text.RegularExpressions.Regex Header =
            new System.Text.RegularExpressions.Regex(@"^Pause (\d+) at ([\d.]+) mm \(layer (\d+)\):$");

        public static SwapSheet Parse(List<string> lines)
        {
            SwapSheet sheet = new SwapSheet();
            SwapPause current = null;
            for (int i = 0; i < lines.Count; i++)
            {
                string line = lines[i].Trim();
                if (line == JobReader.LayerMinutesStart)
                {
                    if (i + 1 < lines.Count)
                    {
                        string[] parts = lines[++i].Trim().Split(' ');
                        sheet.LayerMinutes = new int[parts.Length];
                        for (int k = 0; k < parts.Length; k++)
                            if (!int.TryParse(parts[k], out sheet.LayerMinutes[k])) sheet.LayerMinutes[k] = -1;
                    }
                    continue;
                }
                System.Text.RegularExpressions.Match header = Header.Match(line);
                if (header.Success)
                {
                    current = new SwapPause();
                    current.Number = int.Parse(header.Groups[1].Value);
                    current.Layer = int.Parse(header.Groups[3].Value);
                    sheet.Pauses.Add(current);
                }
                else if (line.Length > 0 && !line.StartsWith("Load") && line != "No pauses needed.")
                {
                    (current != null ? current.Lines : sheet.Load).Add(line);
                }
            }
            return sheet;
        }

        /** The pause the printer stopped at: printers count the layer before it, or the one in it. */
        public SwapPause PauseAt(int layer)
        {
            SwapPause best = null;
            foreach (SwapPause pause in Pauses)
            {
                int gap = Math.Abs(pause.Layer - layer);
                if (gap <= 2 && (best == null || gap < Math.Abs(best.Layer - layer))) best = pause;
            }
            return best;
        }

        /** A Bambu printer moves on to a pause's layer before it stops: the pause is done once it reports that layer. */
        public SwapPause NextPause(int layer)
        {
            foreach (SwapPause pause in Pauses) if (pause.Layer > layer) return pause;
            return null;
        }
    }

    /**
     * The alarm sounds: the page's, made here from the same notes (sounds.json);
     * files in the "my sounds" folder beside the settings in AppData
     * ("local:<file>"); or a sound file picked on this PC.
     *
     * The helper neither carries sound files nor downloads them. Windows
     * Defender's cloud model flagged builds that did either as a trojan, along
     * with reading print files off the printer, which matters more.
     */
    static class Sounds
    {
        public const string FileSound = "file";
        public const string LocalPrefix = "local:";
        public static List<KeyValuePair<string, string>> Choices = new List<KeyValuePair<string, string>>();
        static readonly List<KeyValuePair<string, string>> builtIn = new List<KeyValuePair<string, string>>();
        static readonly Dictionary<string, object[]> notes = new Dictionary<string, object[]>();
        static readonly Dictionary<string, double> lengths = new Dictionary<string, double>();
        static SoundPlayer player;
        // Sound files play through Windows' media player (the one WPF uses): the old media
        // control interface (MCI) fails for MP3s on some PCs with "a problem occurred in
        // initializing MCI". Created on the window's thread, which plays it.
        static System.Windows.Media.MediaPlayer media;
        const int Rate = 22050;
        /** Sounds of this PC's own, picked in the window's "Sounds folder". */
        public static readonly string LocalFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "HueJobPrinterHelper", "my sounds");
        static readonly System.Text.RegularExpressions.Regex SoundName = new System.Text.RegularExpressions.Regex(
            @"^[\p{L}\p{N}_ .()'&,+-]{1,80}\.(mp3|wav)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
        static extern int mciSendString(string command, StringBuilder result, int length, IntPtr callback);

        static Sounds()
        {
            try
            {
                using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("sounds.json"))
                using (StreamReader reader = new StreamReader(stream, Encoding.UTF8))
                {
                    object[] all = new JavaScriptSerializer().DeserializeObject(reader.ReadToEnd()) as object[];
                    foreach (object item in all)
                    {
                        Dictionary<string, object> sound = (Dictionary<string, object>)item;
                        string id = Convert.ToString(sound["id"]);
                        builtIn.Add(new KeyValuePair<string, string>(id, Convert.ToString(sound["label"])));
                        notes[id] = (object[])sound["notes"];
                        lengths[id] = Convert.ToDouble(sound["length"]);
                    }
                }
            }
            catch
            {
                // Without the table only sound files play.
            }
            Refresh();
        }

        /** Lists the sounds again: the page's, then this PC's folder. */
        public static void Refresh()
        {
            List<KeyValuePair<string, string>> list = new List<KeyValuePair<string, string>>(builtIn);
            foreach (string file in Files(LocalFolder))
                list.Add(new KeyValuePair<string, string>(LocalPrefix + file, Label(file)));
            Choices = list;
        }

        static List<string> Files(string folder)
        {
            List<string> files = new List<string>();
            try
            {
                if (!Directory.Exists(folder)) return files;
                foreach (string path in Directory.GetFiles(folder))
                {
                    string name = Path.GetFileName(path);
                    if (SoundName.IsMatch(name)) files.Add(name);
                }
            }
            catch
            {
                // An unreadable folder offers nothing.
            }
            files.Sort(StringComparer.OrdinalIgnoreCase);
            return files;
        }

        /** "heal_jingle-2.mp3" -> "heal jingle 2", as scripts/list-sounds.mjs names them. */
        static string Label(string file)
        {
            string name = Path.GetFileNameWithoutExtension(file);
            name = System.Text.RegularExpressions.Regex.Replace(name, "[-_]+", " ");
            return System.Text.RegularExpressions.Regex.Replace(name, @"\s+", " ").Trim();
        }


        public static bool Known(string id)
        {
            if (notes.ContainsKey(id)) return true;
            foreach (KeyValuePair<string, string> choice in Choices) if (choice.Key == id) return true;
            return false;
        }

        /** Plays a sound once; volume 0 to 100, squared like the page's slider. */
        public static void Play(string id, string file, int volume)
        {
            double gain = Math.Max(0, Math.Min(100, volume)) / 100.0;
            gain *= gain;
            if (id.StartsWith(LocalPrefix))
            {
                file = Path.Combine(LocalFolder, Path.GetFileName(id.Substring(LocalPrefix.Length)));
                id = FileSound;
            }
            if (id == FileSound)
            {
                if (string.IsNullOrEmpty(file) || !System.IO.File.Exists(file)) return;
                try
                {
                    if (media == null) media = new System.Windows.Media.MediaPlayer();
                    media.Stop();
                    media.Close();
                    media.Open(new Uri(Path.GetFullPath(file)));
                    media.Volume = gain;
                    media.Play();
                    return;
                }
                catch
                {
                    // Without Windows' media player, the old interface is tried.
                }
                mciSendString("close huejobsound", null, 0, IntPtr.Zero);
                if (mciSendString("open \"" + file + "\" type mpegvideo alias huejobsound", null, 0, IntPtr.Zero) != 0) return;
                mciSendString("setaudio huejobsound volume to " + (int)Math.Round(gain * 1000), null, 0, IntPtr.Zero);
                mciSendString("play huejobsound", null, 0, IntPtr.Zero);
                return;
            }
            if (!notes.ContainsKey(id)) id = "chime";
            if (!notes.ContainsKey(id)) return;
            try
            {
                byte[] wav = Render(id, gain * 0.6);
                if (player != null) player.Stop();
                player = new SoundPlayer(new MemoryStream(wav));
                player.Play();
            }
            catch
            {
                // No sound device: the alarm window still shows.
            }
        }

        /** The notes mixed into a 16-bit WAV, shaped like the browser's oscillators. */
        public static byte[] Render(string id, double master)
        {
            double seconds = lengths[id];
            foreach (object n in notes[id])
            {
                object[] note = (object[])n;
                seconds = Math.Max(seconds, Convert.ToDouble(note[2]) + Convert.ToDouble(note[3]));
            }
            int count = (int)((seconds + 0.1) * Rate);
            double[] mix = new double[count];
            foreach (object n in notes[id])
            {
                object[] note = (object[])n;
                string wave = Convert.ToString(note[0]);
                double from = Convert.ToDouble(note[1]);
                double start = Convert.ToDouble(note[2]);
                double length = Convert.ToDouble(note[3]);
                double level = Convert.ToDouble(note[4]);
                double to = note.Length > 5 && note[5] != null ? Convert.ToDouble(note[5]) : from;
                int first = (int)(start * Rate);
                int last = Math.Min(count, (int)((start + length) * Rate));
                double phase = 0;
                for (int i = first; i < last; i++)
                {
                    double t = (double)(i - first) / Rate;
                    double f = from + (to - from) * t / length;
                    phase += f / Rate;
                    phase -= Math.Floor(phase);
                    double v;
                    switch (wave)
                    {
                        case "square": v = phase < 0.5 ? 1 : -1; break;
                        case "sawtooth": v = 2 * phase - 1; break;
                        case "triangle": v = 4 * Math.Abs(phase - 0.5) - 1; break;
                        default: v = Math.Sin(2 * Math.PI * phase); break;
                    }
                    double envelope = t < 0.015
                        ? 0.0001 * Math.Pow(level / 0.0001, t / 0.015)
                        : level * Math.Pow(0.0001 / level, (t - 0.015) / Math.Max(0.001, length - 0.015));
                    mix[i] += v * envelope;
                }
            }
            MemoryStream output = new MemoryStream();
            BinaryWriter w = new BinaryWriter(output);
            w.Write(Encoding.ASCII.GetBytes("RIFF"));
            w.Write(36 + count * 2);
            w.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
            w.Write(16);
            w.Write((short)1);
            w.Write((short)1);
            w.Write(Rate);
            w.Write(Rate * 2);
            w.Write((short)2);
            w.Write((short)16);
            w.Write(Encoding.ASCII.GetBytes("data"));
            w.Write(count * 2);
            foreach (double sample in mix)
            {
                double v = Math.Max(-1, Math.Min(1, sample * master));
                w.Write((short)(v * 32767));
            }
            w.Flush();
            return output.ToArray();
        }
    }

    // ---- The look ------------------------------------------------------------------------

    /** HueJob's look: the staff site's dark palette, square corners and monospace type. */
    static class Theme
    {
        public static readonly Color Bg = Color.FromArgb(9, 9, 12);
        public static readonly Color Panel = Color.FromArgb(16, 16, 20);
        public static readonly Color Raised = Color.FromArgb(24, 24, 30);
        public static readonly Color Line = Color.FromArgb(39, 39, 48);
        public static readonly Color Fg = Color.FromArgb(231, 231, 236);
        public static readonly Color Dim = Color.FromArgb(155, 155, 171);
        public static readonly Color Accent = Color.FromArgb(247, 229, 51);
        public static readonly Color AccentInk = Color.FromArgb(32, 30, 3);
        public static readonly Color Ok = Color.FromArgb(74, 222, 128);
        public static readonly Color Warn = Color.FromArgb(255, 162, 46);
        public static readonly Color Bad = Color.FromArgb(255, 92, 92);
        public static readonly Font Mono = MakeFont(9f, FontStyle.Regular);
        public static readonly Font MonoBold = MakeFont(9f, FontStyle.Bold);
        public static readonly Font Small = MakeFont(8f, FontStyle.Regular);
        public static readonly Font SmallBold = MakeFont(8f, FontStyle.Bold);
        public static readonly Font Heading = MakeFont(11f, FontStyle.Bold);
        public static readonly Font Title = MakeFont(13f, FontStyle.Bold);

        static Font MakeFont(float size, FontStyle style)
        {
            foreach (string name in new[] { "Cascadia Mono", "Consolas" })
            {
                Font font = new Font(name, size, style);
                if (font.Name == name) return font;
                font.Dispose();
            }
            return new Font(FontFamily.GenericMonospace, size, style);
        }

        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        /** Styles a form and everything on it, with a dark title bar on Windows 10 and 11. */
        public static void Apply(Form form)
        {
            form.BackColor = Bg;
            form.ForeColor = Fg;
            form.Font = Mono;
            form.HandleCreated += delegate
            {
                int on = 1;
                try
                {
                    if (DwmSetWindowAttribute(form.Handle, 20, ref on, 4) != 0) DwmSetWindowAttribute(form.Handle, 19, ref on, 4);
                }
                catch
                {
                    // An older Windows keeps its own title bar.
                }
            };
            Style(form);
        }

        public static void Style(Control parent)
        {
            foreach (Control control in parent.Controls)
            {
                if (control is TextBox)
                {
                    control.BackColor = Raised;
                    control.ForeColor = Fg;
                    ((TextBox)control).BorderStyle = BorderStyle.FixedSingle;
                }
                else if (control is Button)
                {
                    Flat((Button)control, "primary".Equals(control.Tag));
                }
                else if (control is ComboBox)
                {
                    Combo((ComboBox)control);
                }
                else if (control is Label && !"keep".Equals(control.Tag))
                {
                    control.ForeColor = "dim".Equals(control.Tag) ? Dim : Fg;
                }
                Style(control);
            }
        }

        public static void Flat(Button button, bool primary)
        {
            button.FlatStyle = FlatStyle.Flat;
            button.UseVisualStyleBackColor = false;
            button.Cursor = Cursors.Hand;
            button.BackColor = primary ? Accent : Raised;
            button.ForeColor = primary ? AccentInk : Fg;
            button.FlatAppearance.BorderColor = primary ? Accent : Line;
            button.FlatAppearance.MouseOverBackColor = primary ? Color.FromArgb(255, 240, 110) : Line;
            button.FlatAppearance.MouseDownBackColor = primary ? Color.FromArgb(220, 204, 40) : Panel;
            button.Font = primary ? MonoBold : Mono;
        }

        public static Button MakeButton(string text, bool primary)
        {
            Button button = new Button();
            button.Text = text;
            if (primary) button.Tag = "primary";
            Flat(button, primary);
            return button;
        }

        /** A drop-down list drawn dark, the list too. */
        public static void Combo(ComboBox box)
        {
            if (box.DrawMode != DrawMode.Normal) return;
            box.FlatStyle = FlatStyle.Flat;
            box.BackColor = Raised;
            box.ForeColor = Fg;
            box.DrawMode = DrawMode.OwnerDrawFixed;
            box.ItemHeight = 20;
            box.DrawItem += delegate (object sender, DrawItemEventArgs e)
            {
                if (e.Index < 0) return;
                bool selected = (e.State & DrawItemState.Selected) != 0;
                using (SolidBrush back = new SolidBrush(selected ? Line : Raised)) e.Graphics.FillRectangle(back, e.Bounds);
                Rectangle text = new Rectangle(e.Bounds.X + 4, e.Bounds.Y, e.Bounds.Width - 6, e.Bounds.Height);
                TextRenderer.DrawText(e.Graphics, box.GetItemText(box.Items[e.Index]), box.Font, text, Fg,
                    TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            };
        }

        public static Color Parse(string hex)
        {
            try { return hex != null && hex.Length == 7 ? ColorTranslator.FromHtml(hex) : Color.Empty; }
            catch { return Color.Empty; }
        }

        /** A colour swatch; striped when there is no colour (an empty slot). */
        public static void Swatch(Graphics g, Rectangle rect, string hex)
        {
            Color colour = Parse(hex);
            if (colour.IsEmpty)
            {
                using (System.Drawing.Drawing2D.HatchBrush hatch = new System.Drawing.Drawing2D.HatchBrush(
                    System.Drawing.Drawing2D.HatchStyle.WideUpwardDiagonal, Line, Raised))
                    g.FillRectangle(hatch, rect);
            }
            else
            {
                using (SolidBrush fill = new SolidBrush(colour)) g.FillRectangle(fill, rect);
            }
            using (Pen border = new Pen(Line)) g.DrawRectangle(border, rect);
        }

        /** Draws text wrapped to a width, or only measures it when g is null; returns its height. */
        public static int Text(Graphics g, string text, Font font, Color colour, int x, int y, int width)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            TextFormatFlags flags = TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.Left;
            Size size = TextRenderer.MeasureText(text, font, new Size(Math.Max(20, width), int.MaxValue), flags);
            if (g != null) TextRenderer.DrawText(g, text, font, new Rectangle(x, y, Math.Max(20, width), size.Height), colour, flags);
            return size.Height;
        }
    }

    /** An on/off switch with its words beside it. */
    class ToggleSwitch : CheckBox
    {
        public ToggleSwitch()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Cursor = Cursors.Hand;
            ForeColor = Theme.Fg;
        }

        protected override void OnCheckedChanged(EventArgs e)
        {
            base.OnCheckedChanged(e);
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            using (SolidBrush back = new SolidBrush(Parent != null ? Parent.BackColor : Theme.Bg)) g.FillRectangle(back, ClientRectangle);
            Rectangle track = new Rectangle(0, 3, 30, 16);
            using (SolidBrush fill = new SolidBrush(Checked ? Theme.Accent : Theme.Line)) g.FillRectangle(fill, track);
            Rectangle knob = new Rectangle(Checked ? track.Right - 14 : track.X + 2, track.Y + 2, 12, 12);
            using (SolidBrush fill = new SolidBrush(Checked ? Theme.AccentInk : Theme.Dim)) g.FillRectangle(fill, knob);
            Theme.Text(g, Text, Font, Enabled ? ForeColor : Theme.Dim, 40, 3, Width - 40);
            if (Focused && ShowFocusCues)
                using (Pen focus = new Pen(Theme.Accent)) g.DrawRectangle(focus, track.X, track.Y, track.Width - 1, track.Height - 1);
        }

        /** The height its words need at its width. */
        public int Fit()
        {
            Height = Math.Max(22, Theme.Text(null, Text, Font, ForeColor, 0, 0, Width - 40) + 6);
            return Height;
        }
    }

    /** A flat slider from 0 to 100. */
    class Slider : Control
    {
        int value;
        public event EventHandler ValueChanged;

        public Slider()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            TabStop = true;
            Cursor = Cursors.Hand;
            Height = 24;
        }

        public int Value
        {
            get { return value; }
            set
            {
                int next = Math.Max(0, Math.Min(100, value));
                if (next == this.value) return;
                this.value = next;
                Invalidate();
                if (ValueChanged != null) ValueChanged(this, EventArgs.Empty);
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            using (SolidBrush back = new SolidBrush(Parent != null ? Parent.BackColor : Theme.Bg)) g.FillRectangle(back, ClientRectangle);
            int x = 6 + (int)Math.Round((Width - 12) * value / 100.0);
            int mid = Height / 2;
            using (SolidBrush line = new SolidBrush(Theme.Line)) g.FillRectangle(line, 6, mid - 2, Width - 12, 4);
            using (SolidBrush fill = new SolidBrush(Theme.Accent)) g.FillRectangle(fill, 6, mid - 2, x - 6, 4);
            using (SolidBrush knob = new SolidBrush(Focused ? Theme.Accent : Theme.Fg)) g.FillRectangle(knob, x - 5, mid - 8, 10, 16);
        }

        void SetFrom(int x)
        {
            Value = (int)Math.Round(100.0 * (x - 6) / Math.Max(1, Width - 12));
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            Focus();
            SetFrom(e.X);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (e.Button == MouseButtons.Left) SetFrom(e.X);
        }

        protected override bool IsInputKey(Keys key)
        {
            return key == Keys.Left || key == Keys.Right || key == Keys.Up || key == Keys.Down || base.IsInputKey(key);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Left || e.KeyCode == Keys.Down) Value -= 5;
            if (e.KeyCode == Keys.Right || e.KeyCode == Keys.Up) Value += 5;
        }

        protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }
    }

    // ---- The alarm window and the AMS check ----------------------------------------------------

    /** What the alarm window shows. */
    class Alert
    {
        public string Key = "";
        /** "alarm" (a pause or a failed print), "check" (the AMS before printing) or "finish". */
        public string Kind = "";
        public string PrinterId = "";
        public string Heading = "";
        public string Text = "";
        public AmsCheckResult Check;
        /** The printer waits to be resumed (or will, once the pause asked for lands). */
        public bool CanResume;
        /** Seconds until the helper resumes by itself, or -1. */
        public int AutoIn = -1;
    }

    /** What the helper's AMS check is doing for one printer. */
    class GateState
    {
        public string Job = "";
        public int Run;
        public bool StartDone;
        public bool PausedByUs;
        public int PauseTries;
        public DateTime PauseSentAt = DateTime.MinValue;
        public bool ResumeWhenPaused;
        public string AutoKey = "";
        public DateTime AutoAt = DateTime.MinValue;
        public DateTime ResumeSentAt = DateTime.MinValue;
        /** The layer the printer was resumed at from here, -1 for none. */
        public int ResumeLayer = -1;
        /** Slots swapped during a pause, which the printer still reports as the old spool. */
        public Dictionary<int, SwapMark> Marks = new Dictionary<int, SwapMark>();
        /** Slots seen with no filament during a pause: slot to pause number. */
        public Dictionary<int, int> SeenOut = new Dictionary<int, int>();
        /** The AMS's word for each slot to swap when a pause was first seen: slot to {pause number, state}. */
        public Dictionary<int, int[]> StateAtPause = new Dictionary<int, int[]>();
        // Worked out on each update:
        public string Phase = "";
        public int Pause;
        public bool Waiting;
        public bool Holding;
        public bool Ok;
        public int AutoIn = -1;
        public AmsCheckResult Check;
        /** Stopped for a missing plate marker on a printer set to carry on: resumed from here, no alarm. */
        public bool SkippingPlate;
    }

    /**
     * Holds a print for the AMS check: pauses the printer before the first layer
     * until the spools are confirmed (not when every slot already matches, unless
     * set to), and at each of the print's own pauses waits for the swap to be
     * confirmed. With auto-confirm it resumes by itself, after a short countdown,
     * once every slot matches.
     *
     * The AMS does not read a spool's tag while the printer is paused, so a swapped
     * slot goes on showing the old spool. A slot whose feeder sensor sees the spool
     * pulled out and filament fed back in during a pause counts as swapped, and so
     * does every slot to swap when someone confirms the pause.
     */
    class AmsGate
    {
        public const int AutoSeconds = 10;
        readonly Dictionary<string, GateState> states = new Dictionary<string, GateState>();

        public GateState StateFor(PrinterView v)
        {
            GateState st;
            if (!states.TryGetValue(v.Id, out st) || st.Job != v.File || st.Run != v.Run)
            {
                st = new GateState();
                st.Job = v.File;
                st.Run = v.Run;
                states[v.Id] = st;
            }
            return st;
        }

        /** Follows the feeder sensors through a swap pause, marking slots pulled out and refilled. */
        static void FollowSwaps(PrinterView v, GateState st)
        {
            Dictionary<int, AmsTrayView> trays = new Dictionary<int, AmsTrayView>();
            foreach (AmsUnitView unit in v.Ams) foreach (AmsTrayView tray in unit.Trays) trays[tray.Slot] = tray;
            // A mark ends once the printer reports something other than the old spool (it read the new tag).
            List<int> gone = new List<int>();
            foreach (KeyValuePair<int, SwapMark> mark in st.Marks)
            {
                AmsTrayView tray;
                // One set by hand also ends when its roll is pulled out: what goes in next is not known.
                if (!trays.TryGetValue(mark.Key, out tray) || !AmsCheck.MarkStands(mark.Value, tray) || (mark.Value.How == "told" && tray.Present == 0))
                    gone.Add(mark.Key);
            }
            foreach (int slot in gone) st.Marks.Remove(slot);

            SwapPause here = PauseCodes.SwapAt(v);
            if (here == null) return;
            foreach (KeyValuePair<int, SpoolWant> swap in AmsCheck.SwapsAt(v.Sheet, here.Number))
            {
                AmsTrayView tray;
                if (!trays.TryGetValue(swap.Key, out tray) || tray.Present < 0) continue;
                if (tray.Present == 0 || tray.State == 10)
                {
                    st.SeenOut[swap.Key] = here.Number;
                    st.Marks.Remove(swap.Key);
                    continue;
                }
                // A swap shows as the slot emptied and filled again at this pause, or as the AMS turning
                // the slot to new and unread (state 9) during this pause while it still reports the old one.
                // State 9 on its own is no sign: a slot swapped at an earlier pause, or loaded without being
                // read, stays at 9 for the rest of the print, so it must change to 9 while this pause is on.
                int[] first;
                if (!st.StateAtPause.TryGetValue(swap.Key, out first) || first[0] != here.Number)
                {
                    first = new int[] { here.Number, tray.State };
                    st.StateAtPause[swap.Key] = first;
                }
                bool turnedNew = tray.State == 9 && first[1] != 9;
                int pause;
                bool seenOut = st.SeenOut.TryGetValue(swap.Key, out pause) && pause == here.Number;
                if (!(seenOut || turnedNew) || tray.Empty) continue;
                if (!st.Marks.ContainsKey(swap.Key) && !AmsCheck.SameSpoolColour(swap.Value.Colour, tray.Colour))
                {
                    SwapMark mark = new SwapMark();
                    mark.Want = swap.Value;
                    mark.StaleColour = tray.Colour;
                    mark.StaleIdx = tray.Idx;
                    mark.How = "seen";
                    st.Marks[swap.Key] = mark;
                }
            }
        }

        public GateState Update(PrinterView v, Settings settings, bool skipPlate, Func<string, bool> send)
        {
            GateState st = UpdateCheck(v, settings, send);
            st.SkippingPlate = false;
            // A printer set to carry on past a missing plate marker: resume it, unless the AMS check holds
            // the start (confirming that resumes it). Only before the first layer, where the camera looks.
            if (skipPlate && HelperBuild.CanControl && v.Connected && v.State == "PAUSE" && PauseCodes.IsPlateMarker(v.Error)
                && v.Layer <= 1 && !(st.Phase == "start" && st.Holding && !st.Ok))
            {
                st.SkippingPlate = true;
                DateTime now = DateTime.UtcNow;
                if ((now - st.ResumeSentAt).TotalSeconds > 15 && send("resume"))
                {
                    st.ResumeSentAt = now;
                    st.ResumeLayer = v.Layer;
                    PauseCodes.Log(string.Format("{0:yyyy-MM-dd HH:mm:ss}\t{1}\tresumed by itself: no plate marker (code {2})", DateTime.Now, v.Name, PauseCodes.Hex(v.Error)));
                }
            }
            return st;
        }

        GateState UpdateCheck(PrinterView v, Settings settings, Func<string, bool> send)
        {
            GateState st = StateFor(v);
            st.Phase = "";
            st.Waiting = false;
            st.Holding = false;
            st.AutoIn = -1;
            st.Check = null;
            bool paused = v.State == "PAUSE";
            bool active = v.State == "PREPARE" || v.State == "RUNNING" || paused;
            if (!v.Connected || !active) return st;
            if (v.State == "RUNNING" && v.Layer >= 2) st.StartDone = true;
            // A start check confirmed while the pause asked for had not landed yet: resume once it does.
            if (paused && st.ResumeWhenPaused && v.Layer <= 1)
            {
                st.ResumeWhenPaused = false;
                if (send("resume"))
                {
                    st.ResumeSentAt = DateTime.UtcNow;
                    st.ResumeLayer = v.Layer;
                }
            }
            if (!settings.CheckAms || v.Sheet == null) return st;
            FollowSwaps(v, st);
            AmsCheckResult check = AmsCheck.Run(v, st.Marks);
            st.Check = check;
            if (check == null) return st;
            st.Ok = check.Ok;
            DateTime now = DateTime.UtcNow;
            if (check.Phase == "start")
            {
                if (st.StartDone) return st;
                st.Phase = "start";
                st.Waiting = paused;
                st.Holding = (settings.PauseAtStart && HelperBuild.CanControl) || !check.Ok;
                if (check.Ok && !paused && !st.PausedByUs)
                {
                    // Everything matches before the printer has stopped: nothing to hold it for.
                    st.StartDone = true;
                    st.Holding = false;
                    st.Phase = "";
                    return st;
                }
                if (settings.PauseAtStart && HelperBuild.CanControl && !paused && st.PauseTries < 4 && (now - st.PauseSentAt).TotalSeconds > 20)
                {
                    // Printers can turn a pause down while getting ready; it is asked again until it lands.
                    if (send("pause"))
                    {
                        st.PauseSentAt = now;
                        st.PauseTries++;
                        st.PausedByUs = true;
                    }
                }
            }
            else if (check.Phase == "pause")
            {
                st.StartDone = true;
                st.Phase = "pause";
                st.Pause = check.Pause;
                st.Waiting = true;
                st.Holding = true;
            }
            else
            {
                st.AutoKey = "";
                return st;
            }
            // Resuming by itself: a countdown once everything matches, started again if a slot changes.
            string key = st.Phase + ":" + st.Pause;
            if (settings.AutoConfirm && HelperBuild.CanControl && check.Ok && paused && (now - st.ResumeSentAt).TotalSeconds > 15)
            {
                if (st.AutoKey != key)
                {
                    st.AutoKey = key;
                    st.AutoAt = now.AddSeconds(AutoSeconds);
                }
                st.AutoIn = Math.Max(0, (int)Math.Ceiling((st.AutoAt - now).TotalSeconds));
                if (now >= st.AutoAt) Resume(st, v.Layer, send);
            }
            else if (!check.Ok)
            {
                st.AutoKey = "";
            }
            return st;
        }

        void Resume(GateState st, int layer, Func<string, bool> send)
        {
            if (send("resume"))
            {
                st.ResumeSentAt = DateTime.UtcNow;
                st.ResumeLayer = layer;
            }
            if (st.Phase == "start") st.StartDone = true;
            st.AutoKey = "";
            st.AutoIn = -1;
        }

        /**
         * Someone confirmed the spools: resume, or let the print go on if it has not
         * stopped yet. At a swap pause every slot to swap counts as swapped from then on,
         * since the printer will not read the new tags.
         */
        public void Confirm(PrinterView v, Func<string, bool> send)
        {
            GateState st = StateFor(v);
            if (v.State == "PAUSE")
            {
                SwapPause here = PauseCodes.SwapAt(v);
                if (here != null)
                {
                    Dictionary<int, AmsTrayView> trays = new Dictionary<int, AmsTrayView>();
                    foreach (AmsUnitView unit in v.Ams) foreach (AmsTrayView tray in unit.Trays) trays[tray.Slot] = tray;
                    foreach (KeyValuePair<int, SpoolWant> swap in AmsCheck.SwapsAt(v.Sheet, here.Number))
                    {
                        AmsTrayView tray;
                        if (!trays.TryGetValue(swap.Key, out tray) || tray.Empty) continue;
                        // A mark from an earlier pause is replaced: the slot now holds this pause's spool.
                        SwapMark earlier;
                        st.Marks.TryGetValue(swap.Key, out earlier);
                        if (AmsCheck.MarkStands(earlier, tray))
                        {
                            if (AmsCheck.SameSpool(swap.Value, earlier.Want)) continue;
                        }
                        else if (AmsCheck.SameSpoolColour(swap.Value.Colour, tray.Colour)) continue;
                        SwapMark mark = new SwapMark();
                        mark.Want = swap.Value;
                        mark.StaleColour = tray.Colour;
                        mark.StaleIdx = tray.Idx;
                        mark.How = "confirmed";
                        st.Marks[swap.Key] = mark;
                    }
                }
                st.Phase = v.Layer <= 1 && !st.StartDone ? "start" : "pause";
                Resume(st, v.Layer, send);
            }
            else if (!st.StartDone)
            {
                st.StartDone = true;
                // A pause was asked for and may still land; it is undone when it does.
                if (st.PausedByUs) st.ResumeWhenPaused = true;
            }
        }

        /**
         * Someone said the rolls the print wants are in, though the AMS has not read them:
         * every slot that does not match but has filament in counts as holding its wanted
         * roll, until the AMS reads a tag there or the roll is pulled out. It does not resume.
         */
        public void Loaded(PrinterView v)
        {
            if (!v.Connected) return;
            GateState st = StateFor(v);
            AmsCheckResult check = AmsCheck.Run(v, st.Marks);
            if (check == null) return;
            foreach (SlotRow row in check.Rows)
            {
                if (!row.CanTell) continue;
                SwapMark mark = new SwapMark();
                mark.Want = row.Want;
                mark.StaleColour = row.Have.Colour;
                mark.StaleIdx = row.Have.Idx;
                mark.StaleEmpty = row.Have.Empty;
                mark.How = "told";
                st.Marks[row.Want.Slot] = mark;
            }
        }

        /** What HueJob is told, for its Printer panel. */
        public static Dictionary<string, object> Snapshot(GateState st)
        {
            if (st == null) return null;
            Dictionary<string, object> gate = new Dictionary<string, object>();
            if (st.Phase == "start" || st.Phase == "pause")
            {
                gate["phase"] = st.Phase;
                gate["pause"] = st.Pause;
                gate["waiting"] = st.Waiting;
                gate["ok"] = st.Ok;
                gate["autoResumeIn"] = st.AutoIn >= 0 ? (object)st.AutoIn : null;
            }
            // Slots counted as swapped though the printer still reports the old spool.
            if (st.Marks.Count > 0)
            {
                List<object> swapped = new List<object>();
                foreach (KeyValuePair<int, SwapMark> mark in st.Marks)
                {
                    Dictionary<string, object> m = new Dictionary<string, object>();
                    m["slot"] = mark.Key;
                    m["colour"] = mark.Value.Want.Colour;
                    m["name"] = mark.Value.Want.Name;
                    m["how"] = mark.Value.How;
                    swapped.Add(m);
                }
                gate["swapped"] = swapped;
            }
            return gate.Count > 0 ? gate : null;
        }
    }

    /** Decides when this PC's alarm sounds, the same way the Printer panel does. */
    class LocalAlarm
    {
        readonly Dictionary<string, string> lastStates = new Dictionary<string, string>();
        readonly HashSet<string> finished = new HashSet<string>();
        readonly HashSet<string> acknowledged = new HashSet<string>();
        public Alert Current;

        /** Updates from the printers; true when the alarm to show is a different one. */
        public bool Update(List<PrinterView> printers, Dictionary<string, GateState> gates)
        {
            HashSet<string> waiting = new HashSet<string>();
            Alert first = null;
            foreach (PrinterView p in printers)
            {
                if (string.IsNullOrEmpty(p.State)) continue;
                string before;
                lastStates.TryGetValue(p.Id, out before);
                lastStates[p.Id] = p.State;
                GateState gate;
                gates.TryGetValue(p.Id, out gate);
                string key = null;
                if (p.State == "FINISH")
                {
                    key = p.Id + ":FINISH:" + p.File + ":" + p.Run;
                    // Only a finish seen happening: starting next to a finished printer stays quiet.
                    if (before != null && before != "FINISH" && before != "IDLE") finished.Add(key);
                    if (!finished.Contains(key)) key = null;
                }
                else if (p.State == "PAUSE" && gate != null && gate.SkippingPlate)
                {
                    // No plate marker on a printer set to carry on: resumed from here, nothing to sound for.
                    continue;
                }
                else if (gate != null && gate.Phase == "start" && gate.Holding)
                {
                    key = p.Id + ":START:" + p.File + ":" + p.Run;
                }
                else if (p.State == "PAUSE" && gate != null && gate.ResumeLayer == p.Layer && (DateTime.UtcNow - gate.ResumeSentAt).TotalSeconds < 30)
                {
                    // Resumed from here a moment ago at this layer: the printer has not caught up yet.
                    continue;
                }
                else if (p.State == "FAILED" && PauseCodes.IsCancel(p.Error))
                {
                    // Stopped on purpose: nothing to sound for.
                    continue;
                }
                else if (p.State == "PAUSE" || p.State == "FAILED")
                {
                    key = p.Id + ":" + p.State + ":" + p.File + ":" + p.Run + ":" + (p.State == "PAUSE" ? p.Layer + ":" + p.Error : "");
                }
                if (key == null) continue;
                waiting.Add(key);
                if (first == null && !acknowledged.Contains(key)) first = Build(key, p, gate, printers.Count > 1);
            }
            acknowledged.RemoveWhere(delegate (string k) { return !waiting.Contains(k); });
            finished.RemoveWhere(delegate (string k) { return !waiting.Contains(k); });
            string old = Current != null ? Current.Key : "";
            Current = first;
            return (first != null ? first.Key : "") != old;
        }

        static Alert Build(string key, PrinterView p, GateState gate, bool several)
        {
            Alert alert = new Alert();
            alert.Key = key;
            alert.PrinterId = p.Id;
            string on = several ? p.Name + ": " : "";
            if (gate != null)
            {
                alert.Check = gate.Check;
                alert.AutoIn = gate.AutoIn;
            }
            if (p.State == "FINISH")
            {
                alert.Kind = "finish";
                alert.Heading = on + "The print finished";
                alert.Text = p.File;
                alert.Check = null;
            }
            else if (key.Contains(":START:"))
            {
                alert.Kind = "check";
                alert.Heading = on + "Check the AMS before printing";
                alert.Text = p.State == "PAUSE"
                    ? "The printer is paused before the first layer until you confirm the spools."
                    : gate.PausedByUs
                        ? "The printer is getting ready; the helper has asked it to pause before the first layer."
                        : "Check each slot holds the right spool before the print starts.";
                alert.CanResume = HelperBuild.CanControl && (p.State == "PAUSE" || gate.PausedByUs);
                if (!HelperBuild.CanControl && p.State == "PAUSE") alert.Text += "\n\nResume on the printer or in Bambu Handy once every slot shows OK.";
            }
            else if (p.State == "FAILED")
            {
                alert.Kind = "alarm";
                alert.Heading = on + "The print stopped";
                string failed = PauseCodes.Reason(p.Error, -1, p.Hms);
                alert.Text = "The printer reports a failed print" + (failed != null ? ": " + failed + "." : ".");
                alert.Check = null;
            }
            else
            {
                alert.Kind = "alarm";
                alert.CanResume = HelperBuild.CanControl;
                SwapPause pause = PauseCodes.SwapAt(p);
                string why = PauseCodes.Reason(p.Error, p.Stage, p.Hms);
                alert.Heading = on + (pause != null ? "Swap now: pause " + pause.Number + ", layer " + pause.Layer : "The printer paused");
                if (pause != null)
                {
                    alert.Text = SpoolNames.Plain(string.Join("\n", pause.Lines.ToArray()));
                    alert.Text += "\n\nThe AMS does not read tags while paused: a slot counts as swapped once its spool is pulled out and filament fed back in, or when you confirm.";
                }
                else
                {
                    // Not one of the print's swaps: a problem, or a pause from the printer.
                    alert.Check = null;
                    alert.Text = p.Sheet == null
                        ? "No swap sheet for this print." + (p.SheetError.Length > 0 ? "\n" + p.SheetError : "")
                        : "This is not one of the print's swaps.";
                }
                if (why != null && !(pause != null && why == "a pause in the print file")) alert.Text += "\n\nThe printer says: " + why + ".";
                if (why != null && why.Contains("code ")) alert.Text += "\n" + PauseCodes.WikiUrl;
                if (!HelperBuild.CanControl) alert.Text += "\n\nResume on the printer or in Bambu Handy once every slot shows OK.";
            }
            return alert;
        }

        public void Acknowledge()
        {
            if (Current == null) return;
            acknowledged.Add(Current.Key);
            finished.Remove(Current.Key);
        }
    }

    /** The AMS check as a table: each slot, what the print wants, what is in it. */
    class CheckTable : Control
    {
        List<SlotRow> rows = new List<SlotRow>();
        const int RowHeight = 30;

        public CheckTable()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        public void SetRows(List<SlotRow> list)
        {
            rows = list ?? new List<SlotRow>();
            Height = rows.Count == 0 ? 0 : 22 + rows.Count * RowHeight;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(Theme.Panel);
            if (rows.Count == 0) return;
            int half = (Width - 90) / 2;
            TextRenderer.DrawText(g, "SLOT", Theme.SmallBold, new Point(8, 4), Theme.Dim);
            TextRenderer.DrawText(g, "THE PRINT WANTS", Theme.SmallBold, new Point(70, 4), Theme.Dim);
            TextRenderer.DrawText(g, "THE AMS HAS", Theme.SmallBold, new Point(70 + half, 4), Theme.Dim);
            int y = 22;
            foreach (SlotRow row in rows)
            {
                using (Pen line = new Pen(Theme.Line)) g.DrawLine(line, 0, y, Width, y);
                TextRenderer.DrawText(g, row.Want.Slot.ToString(), Theme.MonoBold, new Point(8, y + 7), Theme.Fg);
                Theme.Swatch(g, new Rectangle(70, y + 6, 18, 18), row.Want.Colour);
                TextRenderer.DrawText(g, row.Want.Name, Theme.Small, new Rectangle(94, y, half - 30, RowHeight), Theme.Fg,
                    TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                bool pulled = row.Have != null && row.Have.Present == 0;
                string have = pulled ? "no filament in" : row.Held != null ? row.Held.Name + (row.Told ? " (set by you)" : " (swapped, tag not read)") : AmsCheck.TrayLabel(row.Have);
                string haveColour = pulled || row.Have == null ? "" : row.Held != null ? row.Held.Colour : row.Have.Empty ? "" : row.Have.Colour;
                Theme.Swatch(g, new Rectangle(70 + half, y + 6, 18, 18), haveColour);
                TextRenderer.DrawText(g, have, Theme.Small, new Rectangle(94 + half, y, half - 40, RowHeight), Theme.Fg,
                    TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                TextRenderer.DrawText(g, row.Ok ? "OK" : "NO", Theme.MonoBold, new Rectangle(Width - 36, y, 30, RowHeight),
                    row.Ok ? Theme.Ok : Theme.Bad, TextFormatFlags.VerticalCenter | TextFormatFlags.Right);
                y += RowHeight;
            }
        }
    }

    /** The alarm on screen: what to do, the AMS check, and resuming the printer. */
    class CheckForm : Form
    {
        readonly Label title = new Label();
        readonly Label body = new Label();
        readonly CheckTable table = new CheckTable();
        readonly Label note = new Label();
        readonly Button resume = Theme.MakeButton("Confirm and resume", true);
        readonly Button stop = Theme.MakeButton("Stop the alarm only", false);
        readonly Button loaded = Theme.MakeButton("These rolls are loaded", true);
        public event EventHandler ResumeClicked;
        /** The rolls the print wants are in, whatever the AMS says. */
        public event EventHandler LoadedClicked;
        public event EventHandler StopClicked;
        public string PrinterId = "";
        /** Which buttons are offered (a control's Visible reads false until its window shows). */
        bool canTell, canResume;

        public CheckForm()
        {
            Text = "HueJob printer helper";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            TopMost = true;
            ShowInTaskbar = true;
            StartPosition = FormStartPosition.CenterScreen;
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
            title.Font = Theme.Title;
            title.Tag = "keep";
            body.Font = Theme.Mono;
            note.Tag = "keep";
            Controls.Add(title);
            Controls.Add(body);
            Controls.Add(table);
            Controls.Add(note);
            Controls.Add(loaded);
            Controls.Add(resume);
            Controls.Add(stop);
            loaded.Click += delegate { if (LoadedClicked != null) LoadedClicked(this, EventArgs.Empty); };
            resume.Click += delegate { if (ResumeClicked != null) ResumeClicked(this, EventArgs.Empty); };
            stop.Click += delegate { if (StopClicked != null) StopClicked(this, EventArgs.Empty); };
            Theme.Apply(this);
            ClientSize = new Size(720, 300);
        }

        public void ShowAlert(Alert alert, bool activate)
        {
            PrinterId = alert.PrinterId;
            title.Text = alert.Heading;
            title.ForeColor = alert.Kind == "finish" ? Theme.Ok : alert.Check != null && alert.Check.Ok ? Theme.Accent : Theme.Warn;
            body.Text = alert.Text;
            table.SetRows(alert.Check != null ? alert.Check.Rows : null);
            bool ok = alert.Check == null || alert.Check.Ok;
            note.Text = alert.Check == null ? ""
                : alert.AutoIn >= 0 ? "Every slot matches: resuming by itself in " + alert.AutoIn + " s."
                : ok ? "Every slot matches the print."
                : alert.CanResume && alert.Check.Phase == "pause" ? "A slot does not match yet. Pull its spool out and feed the new one in, or press Swapped, resume."
                : alert.CanResume ? "A slot does not match the print. Swap it, or resume anyway."
                : "A slot does not match the print. Swap it, or pause the print on the printer to get time.";
            canTell = alert.Check != null && alert.Check.CanTell;
            if (canTell) note.Text += "\nIf the right rolls are in and the AMS has not read them, press These rolls are loaded.";
            loaded.Visible = canTell;
            note.ForeColor = ok ? Theme.Ok : Theme.Bad;
            canResume = alert.CanResume;
            resume.Visible = canResume;
            bool swapPause = alert.Check != null && alert.Check.Phase == "pause";
            resume.Text = alert.Check == null ? "Resume" : ok ? "Confirm and resume" : swapPause ? "Swapped, resume" : "Resume anyway";
            Theme.Flat(resume, ok);
            stop.Text = alert.Kind == "finish" ? "OK, stop the sound" : alert.CanResume ? "Stop the alarm only" : "Done, stop the alarm";
            Arrange();
            if (!Visible) Show();
            if (activate)
            {
                WindowState = FormWindowState.Normal;
                Activate();
            }
        }

        void Arrange()
        {
            int w = ClientSize.Width - 40;
            int y = 18;
            title.SetBounds(20, y, w, Theme.Text(null, title.Text, title.Font, Color.Empty, 0, 0, w) + 4);
            y = title.Bottom + 10;
            body.SetBounds(20, y, w, Theme.Text(null, body.Text, body.Font, Color.Empty, 0, 0, w) + 4);
            y = body.Bottom + 12;
            table.SetBounds(20, y, w, table.Height);
            if (table.Height > 0) y = table.Bottom + 10;
            note.SetBounds(20, y, w, note.Text.Length > 0 ? Theme.Text(null, note.Text, note.Font, Color.Empty, 0, 0, w) + 4 : 0);
            y = note.Bottom + 14;
            if (canTell)
            {
                loaded.SetBounds(20, y, w, 36);
                y = loaded.Bottom + 10;
            }
            int buttonWidth = canResume ? (w - 10) / 2 : w;
            resume.SetBounds(20, y, buttonWidth, 36);
            stop.SetBounds(canResume ? 30 + buttonWidth : 20, y, buttonWidth, 36);
            ClientSize = new Size(ClientSize.Width, y + 36 + 18);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            // Closing the window stops the alarm; it does not resume the printer.
            if (e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                if (StopClicked != null) StopClicked(this, EventArgs.Empty);
                return;
            }
            base.OnFormClosing(e);
        }
    }

    /** One printer in the window: its state, what is in its AMS and what to swap next. */
    class PrinterCard : Control
    {
        public readonly PrinterSettings Printer;
        public readonly Button Edit = Theme.MakeButton("Edit", false);
        public readonly Button Remove = Theme.MakeButton("Remove", false);
        public readonly Button PrintFile = Theme.MakeButton("Print a file", false);
        public readonly Button ReadUnread = Theme.MakeButton("Read unread slots", false);
        public readonly Button Resume = Theme.MakeButton("Confirm and resume", true);
        /** The rolls the print wants are in, though the AMS has not read them. */
        public readonly Button Loaded = Theme.MakeButton("These rolls are loaded", false);
        /** Nozzle heat, for pulling out stuck filament while the print is paused. */
        public readonly Button Heat220 = Theme.MakeButton("Heat nozzle 220 °C", false);
        public readonly Button Heat250 = Theme.MakeButton("Heat nozzle 250 °C", false);
        public readonly Button HeatOff = Theme.MakeButton("Heater off", false);
        /** The nozzle temperature asked for: 220, 250, or 0 for off. */
        public event Action<int> HeatClicked;
        PrinterView view;
        string error = "";
        GateState gate;
        const int Pad = 16;
        const int Square = 18, SquareGap = 3;
        /** Where each spool square of the pause list was drawn, with its tooltip. */
        readonly List<KeyValuePair<Rectangle, string>> squares = new List<KeyValuePair<Rectangle, string>>();
        readonly ToolTip squareTip = new ToolTip();
        string tipShown = null;
        /** Where each AMS slot was drawn, for clicks. */
        readonly List<KeyValuePair<Rectangle, AmsTrayView>> tiles = new List<KeyValuePair<Rectangle, AmsTrayView>>();
        /** A slot whose tag the user asked the AMS to read. */
        public event Action<AmsTrayView> ReadTagClicked;
        /** The slots the AMS has filament in but has not read, which the user asked it to read. */
        public event Action<List<AmsTrayView>> ReadUnreadClicked;
        /** A sliced file dropped on the card, to print on this printer. */
        public event Action<string> FileDropped;

        public PrinterCard(PrinterSettings printer)
        {
            Printer = printer;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Theme.Panel;
            ForeColor = Theme.Fg;
            Font = Theme.Mono;
            Margin = new Padding(0, 0, 0, 12);
            Edit.Size = new Size(64, 26);
            Remove.Size = new Size(80, 26);
            Resume.Size = new Size(210, 32);
            Resume.Visible = false;
            Loaded.Size = new Size(210, 32);
            Loaded.Visible = false;
            PrintFile.Size = new Size(110, 26);
            PrintFile.Visible = HelperBuild.CanControl;
            ReadUnread.Size = new Size(160, 26);
            ReadUnread.Visible = false;
            ReadUnread.Click += delegate
            {
                List<AmsTrayView> unread = Unread(view);
                if (unread.Count > 0 && ReadUnreadClicked != null) ReadUnreadClicked(unread);
            };
            foreach (Button heat in new[] { Heat220, Heat250, HeatOff })
            {
                heat.Size = new Size(heat == HeatOff ? 120 : 180, 26);
                heat.Visible = false;
                int temp = heat == Heat220 ? 220 : heat == Heat250 ? 250 : 0;
                heat.Click += delegate { if (HeatClicked != null) HeatClicked(temp); };
                Controls.Add(heat);
            }
            AllowDrop = HelperBuild.CanControl;
            Controls.Add(Edit);
            Controls.Add(Remove);
            Controls.Add(PrintFile);
            Controls.Add(ReadUnread);
            Controls.Add(Loaded);
            Controls.Add(Resume);
        }

        /**
         * Slots with filament in them that the AMS shows nothing for: a spool put in while the
         * printer was paused or busy, or before the AMS was ready, whose tag was never read.
         */
        public static List<AmsTrayView> Unread(PrinterView v)
        {
            List<AmsTrayView> unread = new List<AmsTrayView>();
            if (v == null || v.Ams == null) return unread;
            foreach (AmsUnitView unit in v.Ams)
                foreach (AmsTrayView tray in unit.Trays)
                    if (tray.Empty && !tray.Reading && (tray.Present == 1 || (tray.Present < 0 && tray.State == 9))) unread.Add(tray);
            return unread;
        }

        public void Show(PrinterView v, string errorText, GateState g)
        {
            view = v;
            error = errorText ?? "";
            gate = g;
            bool paused = v != null && v.Connected && v.State == "PAUSE";
            Resume.Visible = paused && HelperBuild.CanControl;
            Loaded.Visible = v != null && v.Connected && g != null && g.Check != null && g.Check.CanTell;
            bool heatable = HelperBuild.CanControl && v != null && v.Connected;
            Heat220.Visible = Heat250.Visible = HeatOff.Visible = heatable;
            // The AMS is not asked to read tags while it may be feeding a print.
            bool busy = v != null && (v.State == "RUNNING" || v.State == "PREPARE");
            ReadUnread.Visible = HelperBuild.CanControl && v != null && v.Connected && !busy && Unread(v).Count > 0;
            bool ok = g == null || g.Check == null || g.Check.Ok;
            bool checking = g != null && (g.Phase == "start" || g.Phase == "pause");
            Resume.Text = !checking ? "Resume" : ok ? "Confirm and resume" : g.Phase == "pause" ? "Swapped, resume" : "Resume anyway";
            Theme.Flat(Resume, ok);
            Fit();
            Invalidate();
        }

        public void Fit()
        {
            int height = Arrange(null);
            if (Height != height) Height = height;
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            Fit();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(BackColor);
            Color edge = gate != null && gate.Check != null && gate.Phase.Length > 0 ? (gate.Check.Ok ? Theme.Ok : Theme.Bad) : Theme.Line;
            using (Pen border = new Pen(Theme.Line)) e.Graphics.DrawRectangle(border, 0, 0, Width - 1, Height - 1);
            using (SolidBrush strip = new SolidBrush(edge == Theme.Line ? Theme.Accent : edge)) e.Graphics.FillRectangle(strip, 0, 0, 3, Height);
            Arrange(e.Graphics);
        }

        void StateOf(out string word, out Color colour)
        {
            if (view == null || !view.Connected) { word = "OFFLINE"; colour = Theme.Bad; return; }
            switch (view.State)
            {
                case "RUNNING": word = "PRINTING"; colour = Theme.Accent; return;
                case "PAUSE": word = "PAUSED"; colour = Theme.Warn; return;
                case "PREPARE": word = "GETTING READY"; colour = Theme.Accent; return;
                case "FINISH": word = "FINISHED"; colour = Theme.Ok; return;
                case "FAILED": word = "FAILED"; colour = Theme.Bad; return;
                case "": word = "CONNECTED"; colour = Theme.Dim; return;
                default: word = "IDLE"; colour = Theme.Dim; return;
            }
        }

        static string Duration(int minutes)
        {
            return minutes >= 60 ? (minutes / 60) + " h " + (minutes % 60) + " min" : minutes + " min";
        }

        string Detail()
        {
            if (view == null || !view.Connected) return error;
            List<string> parts = new List<string>();
            if (view.Layer >= 0 && view.TotalLayers > 0) parts.Add("layer " + view.Layer + " of " + view.TotalLayers);
            if (view.Percent >= 0 && view.State == "RUNNING") parts.Add(view.Percent + "%");
            if (view.RemainingMin > 0 && view.State == "RUNNING") parts.Add(Duration(view.RemainingMin) + " left");
            return string.Join("  ·  ", parts.ToArray());
        }

        static string DroppedFile(DragEventArgs e)
        {
            string[] files = e.Data.GetDataPresent(DataFormats.FileDrop) ? e.Data.GetData(DataFormats.FileDrop) as string[] : null;
            return files != null && files.Length == 1 && files[0].EndsWith(".3mf", StringComparison.OrdinalIgnoreCase) ? files[0] : null;
        }

        protected override void OnDragEnter(DragEventArgs e)
        {
            base.OnDragEnter(e);
            e.Effect = DroppedFile(e) != null ? DragDropEffects.Copy : DragDropEffects.None;
        }

        protected override void OnDragDrop(DragEventArgs e)
        {
            base.OnDragDrop(e);
            string file = DroppedFile(e);
            if (file != null && FileDropped != null) BeginInvoke((Action)delegate { FileDropped(file); });
        }

        /** A band's spool as a square of its colour, with its slot number on it. */
        static void DrawSpoolSquare(Graphics g, Rectangle box, ColourBand band, bool dim)
        {
            Color colour = Theme.Line;
            try { if (band.Colour.Length == 7) colour = ColorTranslator.FromHtml(band.Colour); } catch { }
            using (SolidBrush fill = new SolidBrush(colour)) g.FillRectangle(fill, box);
            bool light = colour.R * 299 + colour.G * 587 + colour.B * 114 > 140000;
            TextRenderer.DrawText(g, band.Slot.ToString(), Theme.SmallBold, box, light ? Color.Black : Color.White,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
            if (dim) using (SolidBrush shade = new SolidBrush(Color.FromArgb(110, Theme.Panel))) g.FillRectangle(shade, box);
            using (Pen edge = new Pen(Theme.Line)) g.DrawRectangle(edge, box.X, box.Y, box.Width - 1, box.Height - 1);
        }

        /** "Slot 2: PLA Basic - Bambu Green, layers 21-30". */
        static string SpoolTip(ColourBand band)
        {
            string name = System.Text.RegularExpressions.Regex.Replace(band.Name, @"\s*\(#[0-9A-Fa-f]{6}\)\s*$", "");
            return "Slot " + band.Slot + ": " + name + ", layers " + band.FirstLayer + "-" + band.LastLayer;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            string tip = null;
            foreach (KeyValuePair<Rectangle, string> square in squares)
                if (square.Key.Contains(e.Location)) { tip = square.Value; break; }
            if (tip == tipShown) return;
            tipShown = tip;
            if (tip == null) squareTip.Hide(this);
            else squareTip.Show(tip, this, e.X + 12, e.Y + 16);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            tipShown = null;
            squareTip.Hide(this);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (!HelperBuild.CanControl || view == null || !view.Connected) return;
            foreach (KeyValuePair<Rectangle, AmsTrayView> tile in tiles)
            {
                if (!tile.Key.Contains(e.Location)) continue;
                AmsTrayView tray = tile.Value;
                ContextMenu menu = new ContextMenu();
                menu.MenuItems.Add("Ask the AMS to read slot " + tray.Slot + "'s tag", delegate
                {
                    if (ReadTagClicked != null) ReadTagClicked(tray);
                });
                menu.Show(this, e.Location);
                return;
            }
        }

        /** Lays the card out, drawing it when given a Graphics; returns the height it needs. */
        int Arrange(Graphics g)
        {
            if (g != null) { tiles.Clear(); squares.Clear(); }
            int w = Math.Max(200, Width - 2 * Pad);
            Remove.Location = new Point(Width - Pad - Remove.Width, 12);
            Edit.Location = new Point(Remove.Left - 6 - Edit.Width, 12);
            PrintFile.Location = new Point(Edit.Left - 6 - PrintFile.Width, 12);
            ReadUnread.Location = new Point((PrintFile.Visible ? PrintFile.Left : Edit.Left) - 6 - ReadUnread.Width, 12);
            int y = 14;
            // Name and state.
            Size nameSize = TextRenderer.MeasureText(Printer.Name, Theme.Heading);
            if (g != null) TextRenderer.DrawText(g, Printer.Name, Theme.Heading, new Point(Pad, y), Theme.Fg);
            string word;
            Color colour;
            StateOf(out word, out colour);
            Size wordSize = TextRenderer.MeasureText(word, Theme.SmallBold);
            Rectangle pill = new Rectangle(Pad + nameSize.Width + 8, y + 3, wordSize.Width + 6, wordSize.Height + 2);
            if (g != null)
            {
                using (Pen p = new Pen(colour)) g.DrawRectangle(p, pill);
                TextRenderer.DrawText(g, word, Theme.SmallBold, new Point(pill.X + 3, pill.Y + 1), colour);
            }
            y += nameSize.Height + 2;
            y += Theme.Text(g, Printer.Ip + "  ·  " + Printer.Serial, Theme.Small, Theme.Dim, Pad, y, w) + 6;
            string detail = Detail();
            if (detail.Length > 0) y += Theme.Text(g, detail, Theme.Mono, view != null && view.Connected ? Theme.Fg : Theme.Bad, Pad, y, w) + 4;
            if (view != null && view.Connected && view.TotalLayers > 0 && view.Layer >= 0 && (view.State == "RUNNING" || view.State == "PAUSE"))
            {
                if (g != null)
                {
                    using (SolidBrush back = new SolidBrush(Theme.Line)) g.FillRectangle(back, Pad, y, w, 6);
                    using (SolidBrush fill = new SolidBrush(view.State == "PAUSE" ? Theme.Warn : Theme.Accent))
                        g.FillRectangle(fill, Pad, y, (int)(w * Math.Min(1.0, view.Layer / (double)view.TotalLayers)), 6);
                }
                y += 12;
                // The print's colours from the bed up, under the progress: what has printed and what is to come.
                if (view.Bands.Count > 0)
                {
                    if (g != null) DrawBands(g, new Rectangle(Pad, y, w, 14));
                    y += 20;
                }
            }
            if (view != null && view.Connected && view.File.Length > 0) y += Theme.Text(g, view.File, Theme.Small, Theme.Dim, Pad, y, w) + 4;

            // The AMS, slot by slot, marked against the check.
            if (view != null && view.Connected && view.Ams.Count > 0)
            {
                Dictionary<int, SlotRow> verdict = new Dictionary<int, SlotRow>();
                if (gate != null && gate.Check != null) foreach (SlotRow row in gate.Check.Rows) verdict[row.Want.Slot] = row;
                foreach (AmsUnitView unit in view.Ams)
                {
                    y += 6;
                    y += Theme.Text(g, "AMS " + (unit.Unit + 1), Theme.SmallBold, Theme.Dim, Pad, y, w) + 2;
                    int tileW = (w - 3 * 8) / 4;
                    const int tileH = 62;
                    foreach (AmsTrayView tray in unit.Trays)
                    {
                        Rectangle tile = new Rectangle(Pad + tray.Tray * (tileW + 8), y, tileW, tileH);
                        if (g != null) tiles.Add(new KeyValuePair<Rectangle, AmsTrayView>(tile, tray));
                        if (g != null)
                        {
                            SlotRow row;
                            bool known = verdict.TryGetValue(tray.Slot, out row);
                            bool pulled = tray.Present == 0;
                            SpoolWant held = known && !pulled ? row.Held : null;
                            bool swapped = held != null;
                            // The slot being fed now gets a tinted tile.
                            Color tileBack = tray.Loaded
                                ? Color.FromArgb((Theme.Raised.R * 2 + Theme.Accent.R) / 3, (Theme.Raised.G * 2 + Theme.Accent.G) / 3, (Theme.Raised.B * 2 + Theme.Accent.B) / 3)
                                : Theme.Raised;
                            using (SolidBrush back = new SolidBrush(tileBack)) g.FillRectangle(back, tile);
                            if (tray.Loaded)
                                using (SolidBrush mark = new SolidBrush(Theme.Accent)) g.FillRectangle(mark, tile.X, tile.Y, 3, tile.Height);
                            using (Pen border = new Pen(known ? (row.Ok ? Theme.Ok : Theme.Bad) : Theme.Line)) g.DrawRectangle(border, tile);
                            Theme.Swatch(g, new Rectangle(tile.X + 8, tile.Y + 8, 26, 26), swapped ? held.Colour : pulled || tray.Empty ? "" : tray.Colour);
                            TextRenderer.DrawText(g, "SLOT " + tray.Slot, Theme.SmallBold, new Point(tile.X + 42, tile.Y + 7), Theme.Fg);
                            string line = "empty", colourName = "";
                            bool near = false;
                            if (pulled) line = "no filament in";
                            else if (tray.Empty && tray.Present == 1 && !swapped)
                            {
                                line = "filament in";
                                colourName = "not read";
                            }
                            else if (swapped)
                            {
                                line = row.Told ? "set by you" : "swapped";
                                colourName = held.Name;
                            }
                            else if (!tray.Empty) SpoolNames.Name(tray, out line, out colourName, out near);
                            TextRenderer.DrawText(g, line, Theme.Small, new Rectangle(tile.X + 42, tile.Y + 22, tileW - 46, 14), Theme.Dim,
                                TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                            bool showRemain = tray.Remain >= 0 && !pulled && !swapped;
                            TextRenderer.DrawText(g, (near ? "~" : "") + colourName, Theme.SmallBold,
                                new Rectangle(tile.X + 8, tile.Y + 38, tileW - 12 - (showRemain ? 36 : 0), 14),
                                Theme.Fg, TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                            if (showRemain)
                            {
                                // What is left on the spool, as the AMS estimates it for a tagged Bambu spool.
                                Color level = tray.Remain <= 10 ? Theme.Bad : tray.Remain <= 25 ? Theme.Warn : Theme.Dim;
                                TextRenderer.DrawText(g, tray.Remain + "%", Theme.Small, new Rectangle(tile.Right - 40, tile.Y + 38, 34, 14),
                                    level, TextFormatFlags.Right | TextFormatFlags.NoPrefix);
                                using (SolidBrush track = new SolidBrush(Theme.Line)) g.FillRectangle(track, tile.X + 8, tile.Bottom - 7, tile.Width - 16, 3);
                                using (SolidBrush fill = new SolidBrush(tray.Remain <= 25 ? level : Theme.Ok))
                                    g.FillRectangle(fill, tile.X + 8, tile.Bottom - 7, (tile.Width - 16) * tray.Remain / 100, 3);
                            }
                            if (known)
                                TextRenderer.DrawText(g, row.Ok ? "OK" : "NO", Theme.SmallBold, new Rectangle(tile.Right - 30, tile.Y + 6, 24, 14),
                                    row.Ok ? Theme.Ok : Theme.Bad, TextFormatFlags.Right);
                        }
                    }
                    y += tileH + 2;
                }
            }

            // The check in words.
            if (gate != null && gate.Check != null)
            {
                AmsCheckResult check = gate.Check;
                string when = check.Phase == "start" ? "Before printing" : check.Phase == "pause" ? "After pause " + check.Pause : "Now";
                y += 8;
                y += Theme.Text(g, when + ": " + (check.Ok ? "the AMS matches the print." : "the AMS does not match the print."),
                    Theme.MonoBold, check.Ok ? Theme.Ok : Theme.Bad, Pad, y, w) + 2;
                foreach (SlotRow row in check.Rows)
                {
                    if (!row.Ok) y += Theme.Text(g, "Slot " + row.Want.Slot + " wants " + row.Want.Name + ": " + row.Problem, Theme.Mono, Theme.Bad, Pad, y, w) + 2;
                    else if (row.Told) y += Theme.Text(g, "Slot " + row.Want.Slot + ": " + row.Want.Name + ", set by you (the AMS has not read it)", Theme.Mono, Theme.Dim, Pad, y, w) + 2;
                    else if (row.Swapped) y += Theme.Text(g, "Slot " + row.Want.Slot + ": swapped to " + row.Want.Name + " (the printer still shows the old spool until it reads the tag)", Theme.Mono, Theme.Dim, Pad, y, w) + 2;
                }
                if (gate.AutoIn >= 0) y += Theme.Text(g, "Resuming by itself in " + gate.AutoIn + " s.", Theme.Mono, Theme.Ok, Pad, y, w) + 2;
                if (!HelperBuild.CanControl && view != null && view.State == "PAUSE")
                    y += Theme.Text(g, "Resume on the printer or in Bambu Handy once every slot shows OK.", Theme.Mono, Theme.Dim, Pad, y, w) + 2;
            }

            // Every pause, pinned: done, now, next and later, with rough times.
            List<TimelineRow> timeline = Timeline();
            if (timeline.Count > 0)
            {
                y += 10;
                y += Theme.Text(g, "PAUSES", Theme.SmallBold, Theme.Dim, Pad, y, w) + 2;
                // The spools printed from each row on, as slot-numbered squares lined up on the right.
                int most = 0;
                foreach (TimelineRow row in timeline) most = Math.Max(most, row.Bands.Count);
                int column = most * (Square + SquareGap);
                foreach (TimelineRow row in timeline)
                {
                    string mark = row.Kind == "done" ? "✓ " : row.Kind == "now" ? "▶ " : row.Kind == "next" ? "→ " : "  ";
                    Color c = row.Kind == "done" ? Theme.Dim : row.Kind == "now" ? Theme.Warn : row.Kind == "next" ? Theme.Accent : Theme.Fg;
                    int height = Theme.Text(g, mark + row.Text, row.Kind == "now" || row.Kind == "next" ? Theme.MonoBold : Theme.Mono, c, Pad, y, w - column - 8);
                    int x = Pad + w - row.Bands.Count * (Square + SquareGap) + SquareGap;
                    foreach (ColourBand band in row.Bands)
                    {
                        Rectangle box = new Rectangle(x, y + Math.Max(0, (height - Square) / 2), Square, Square);
                        if (g != null) DrawSpoolSquare(g, box, band, row.Kind == "done");
                        if (g != null) squares.Add(new KeyValuePair<Rectangle, string>(box, SpoolTip(band)));
                        x += Square + SquareGap;
                    }
                    y += Math.Max(height, row.Bands.Count > 0 ? Square : 0) + 3;
                }
            }

            // What to swap: now, or at the next pause.
            foreach (KeyValuePair<string, bool> line in SwapLines())
            {
                if (line.Value) y += 6;
                y += Theme.Text(g, line.Key, line.Value ? Theme.MonoBold : Theme.Mono, line.Value ? Theme.Fg : Theme.Dim, Pad, y, w) + 2;
            }

            if (Heat220.Visible)
            {
                y += 10;
                string nozzle = view.Nozzle < 0 ? "Nozzle" :
                    "Nozzle " + view.Nozzle + " °C" + (view.NozzleTarget >= 0 ? " / target " + view.NozzleTarget + " °C" : "");
                y += Theme.Text(g, nozzle, Theme.Mono, Theme.Dim, Pad, y, w) + 4;
                Heat220.Location = new Point(Pad, y);
                Heat250.Location = new Point(Heat220.Right + 8, y);
                HeatOff.Location = new Point(Heat250.Right + 8, y);
                y += Heat220.Height;
            }

            if (Resume.Visible || Loaded.Visible)
            {
                y += 10;
                Loaded.Location = new Point(Pad, y);
                Resume.Location = new Point(Loaded.Visible ? Loaded.Right + 8 : Pad, y);
                y += Resume.Height;
            }
            return y + 16;
        }

        /** The colour bands as a strip, each as wide as its layers, printed ones dimmed, with a mark at the layer now. */
        void DrawBands(Graphics g, Rectangle area)
        {
            int total = Math.Max(view.TotalLayers, view.Bands[view.Bands.Count - 1].LastLayer);
            if (total <= 0) return;
            foreach (ColourBand band in view.Bands)
            {
                int x0 = area.X + (int)Math.Round(area.Width * (band.FirstLayer - 1) / (double)total);
                int x1 = area.X + (int)Math.Round(area.Width * band.LastLayer / (double)total);
                Rectangle part = new Rectangle(x0, area.Y, Math.Max(1, x1 - x0), area.Height);
                Color colour = band.Colour.Length == 7 ? ColorTranslator.FromHtml(band.Colour) : Theme.Line;
                using (SolidBrush brush = new SolidBrush(colour)) g.FillRectangle(brush, part);
                // Printed layers are dimmed.
                if (view.Layer >= band.LastLayer)
                    using (SolidBrush shade = new SolidBrush(Color.FromArgb(150, Theme.Panel))) g.FillRectangle(shade, part);
                else if (view.Layer >= band.FirstLayer)
                {
                    int done = area.X + (int)Math.Round(area.Width * view.Layer / (double)total);
                    using (SolidBrush shade = new SolidBrush(Color.FromArgb(150, Theme.Panel))) g.FillRectangle(shade, x0, area.Y, Math.Max(0, done - x0), area.Height);
                }
                using (Pen edge = new Pen(Theme.Line)) g.DrawRectangle(edge, part.X, part.Y, part.Width - 1, part.Height - 1);
            }
            // Where the print is now.
            if (view.Layer > 0)
            {
                int at = area.X + (int)Math.Round(area.Width * Math.Min(1.0, view.Layer / (double)total));
                using (Pen now = new Pen(Theme.Fg, 2)) g.DrawLine(now, at, area.Y - 3, at, area.Bottom + 2);
            }
        }

        /** Lines about swapping, each marked true when it is a heading. */
        List<KeyValuePair<string, bool>> SwapLines()
        {
            List<KeyValuePair<string, bool>> lines = new List<KeyValuePair<string, bool>>();
            if (view == null || !view.Connected) return lines;
            bool active = view.State == "RUNNING" || view.State == "PAUSE" || view.State == "PREPARE";
            if (!active) return lines;
            if (view.Sheet == null)
            {
                lines.Add(new KeyValuePair<string, bool>(view.SheetError.Length > 0
                    ? "No swap sheet: " + view.SheetError
                    : "Reading this print's swap sheet from the printer…", false));
                return lines;
            }
            if (view.SheetSource.Length > 0) lines.Add(new KeyValuePair<string, bool>(view.SheetSource, false));
            if (view.State == "PAUSE")
            {
                SwapPause now = PauseCodes.SwapAt(view);
                if (now != null)
                {
                    lines.Add(new KeyValuePair<string, bool>("Swap now, pause " + now.Number + " at layer " + now.Layer + ":", true));
                    foreach (string line in now.Lines) lines.Add(new KeyValuePair<string, bool>(SpoolNames.Plain(line), false));
                    return lines;
                }
                string why = PauseCodes.Reason(view.Error, view.Stage, view.Hms);
                lines.Add(new KeyValuePair<string, bool>("Paused, not for a swap" + (why != null ? ": " + why : "") + ".", true));
            }
            if (view.State == "PREPARE" || view.Layer <= 1)
            {
                lines.Add(new KeyValuePair<string, bool>("Load before printing:", true));
                foreach (string line in view.Sheet.Load) lines.Add(new KeyValuePair<string, bool>(SpoolNames.Plain(line), false));
            }
            SwapPause next = view.Sheet.NextPause(Math.Max(0, view.Layer));
            if (next == null) return lines;
            lines.Add(new KeyValuePair<string, bool>("At pause " + next.Number + ", swap:", true));
            foreach (string line in next.Lines) lines.Add(new KeyValuePair<string, bool>(SpoolNames.Plain(line), false));
            return lines;
        }

        /**
         * Rough minutes until a layer. With the slicer's time left at each layer, the share of
         * the printer's time left that comes before that layer; without, the printer's time
         * left shared evenly over the layers left (far off for a print whose top layers are small).
         */
        int MinutesUntil(int layer)
        {
            if (view.RemainingMin < 0 || view.TotalLayers <= view.Layer || view.Layer < 0) return -1;
            int[] slicer = view.Sheet == null ? null : view.Sheet.LayerMinutes;
            int now = Math.Max(1, view.Layer);
            if (slicer != null && layer < slicer.Length && now < slicer.Length && slicer[now] > 0 && slicer[layer] >= 0 && slicer[layer] <= slicer[now])
                return Math.Max(0, (int)Math.Round(view.RemainingMin * (1.0 - (double)slicer[layer] / slicer[now])));
            return Math.Max(0, (int)Math.Round((double)view.RemainingMin * (layer - view.Layer) / (view.TotalLayers - view.Layer)));
        }

        string When(int minutes)
        {
            if (minutes < 0) return "";
            if (view.State == "PAUSE") return "about " + Duration(minutes) + " after resuming";
            return "in about " + Duration(minutes) + " (" + DateTime.Now.AddMinutes(minutes).ToString("HH:mm") + ")";
        }

        /** Every pause in the print, then the finish: "done", "now", "next" or "later" with its text. */
        /** One row of the pause list: "done", "now", "next" or "later", its text, and the spools printed from there. */
        public class TimelineRow
        {
            public string Kind = "", Text = "";
            public List<ColourBand> Bands = new List<ColourBand>();
        }

        /**
         * The spools used in layers first to last, once each, in slot order; a spool's
         * layers run from its first to its last band there. A band split across rows shows
         * in each.
         */
        public static List<ColourBand> BandsBetween(List<ColourBand> bands, int first, int last)
        {
            List<ColourBand> found = new List<ColourBand>();
            foreach (ColourBand band in bands)
            {
                if (band.LastLayer < first || band.FirstLayer > last) continue;
                ColourBand seen = found.Find(b => b.Slot == band.Slot && b.Colour == band.Colour);
                if (seen == null)
                {
                    found.Add(new ColourBand { FirstLayer = band.FirstLayer, LastLayer = band.LastLayer, Slot = band.Slot, Name = band.Name, Colour = band.Colour });
                    continue;
                }
                seen.FirstLayer = Math.Min(seen.FirstLayer, band.FirstLayer);
                seen.LastLayer = Math.Max(seen.LastLayer, band.LastLayer);
            }
            found.Sort((a, b) => a.Slot.CompareTo(b.Slot));
            return found;
        }

        public List<TimelineRow> Timeline()
        {
            List<TimelineRow> rows = new List<TimelineRow>();
            if (view == null || !view.Connected || view.Sheet == null || view.Sheet.Pauses.Count == 0) return rows;
            if (view.State != "RUNNING" && view.State != "PAUSE" && view.State != "PREPARE") return rows;
            SwapPause here = PauseCodes.SwapAt(view);
            List<ColourBand> bands = view.Bands ?? new List<ColourBand>();
            int top = Math.Max(view.TotalLayers, bands.Count > 0 ? bands[bands.Count - 1].LastLayer : 0);
            List<SwapPause> pauses = view.Sheet.Pauses;

            TimelineRow start = new TimelineRow();
            bool starting = view.State == "PREPARE" || view.Layer <= 1;
            start.Kind = starting ? "now" : "done";
            start.Text = "Start  ·  layer 1" + (starting ? "  ·  now" : "  ·  done");
            start.Bands = BandsBetween(bands, 1, pauses[0].Layer - 1);
            rows.Add(start);

            bool nextShown = false;
            for (int i = 0; i < pauses.Count; i++)
            {
                SwapPause pause = pauses[i];
                TimelineRow row = new TimelineRow();
                string text = "Pause " + pause.Number + "  ·  layer " + pause.Layer;
                if (here != null && pause.Number == here.Number) { row.Kind = "now"; row.Text = text + "  ·  now"; }
                else if (pause.Layer <= view.Layer) { row.Kind = "done"; row.Text = text + "  ·  done"; }
                else
                {
                    string when = When(MinutesUntil(pause.Layer));
                    row.Kind = nextShown ? "later" : "next";
                    row.Text = text + (when.Length > 0 ? "  ·  " + when : "");
                    nextShown = true;
                }
                row.Bands = BandsBetween(bands, pause.Layer, i + 1 < pauses.Count ? pauses[i + 1].Layer - 1 : Math.Max(top, pause.Layer));
                rows.Add(row);
            }
            string finish = view.TotalLayers > 0 ? When(MinutesUntil(view.TotalLayers)) : "";
            TimelineRow end = new TimelineRow();
            end.Kind = "later";
            end.Text = "Finish" + (finish.Length > 0 ? "  ·  " + finish : "");
            rows.Add(end);
            return rows;
        }
    }

    // ---- HueJob ---------------------------------------------------------------------

    class HueJobLink
    {
        readonly Func<List<Dictionary<string, object>>> states;
        readonly Func<Settings> settings;
        readonly Action<string, string> onCommand;
        string lastSent = "";
        DateTime lastPost = DateTime.MinValue;
        public string Status = "Not sent yet";
        public bool Unlinked;

        public HueJobLink(Func<Settings> settings, Func<List<Dictionary<string, object>>> states, Action<string, string> onCommand)
        {
            this.settings = settings;
            this.states = states;
            this.onCommand = onCommand;
        }

        public void Start()
        {
            Thread thread = new Thread(delegate ()
            {
                while (true)
                {
                    Thread.Sleep(1000);
                    try { Tick(); } catch { }
                }
            });
            thread.IsBackground = true;
            thread.Start();
        }

        void Tick()
        {
            Settings current = settings();
            if (current.LocalOnly)
            {
                Status = "Only on this PC: nothing is sent to HueJob.";
                return;
            }
            if (string.IsNullOrEmpty(current.Url) || string.IsNullOrEmpty(current.Key))
            {
                Status = "Not linked to HueJob yet";
                return;
            }
            Dictionary<string, object> body = new Dictionary<string, object>();
            body["printers"] = states();
            string payload = new JavaScriptSerializer().Serialize(body);
            double since = (DateTime.UtcNow - lastPost).TotalSeconds;
            // What changed within a few seconds, and a sign of life every half minute; every few
            // seconds while a print is getting ready or paused, so a resume asked for on the site
            // comes back quickly.
            bool waiting = payload.Contains("\"PAUSE\"") || payload.Contains("\"PREPARE\"");
            if ((payload == lastSent && since < (waiting ? 3 : 30)) || since < 3) return;
            lastPost = DateTime.UtcNow;
            try
            {
                HttpWebRequest request = (HttpWebRequest)WebRequest.Create(current.Url.TrimEnd('/') + "/api/huejob/printer/relay");
                request.Method = "POST";
                request.ContentType = "application/json";
                request.Headers["Authorization"] = "Bearer " + current.Key;
                request.Timeout = 15000;
                request.UserAgent = "HueJobPrinterHelper/1.0";
                byte[] bytes = Encoding.UTF8.GetBytes(payload);
                request.ContentLength = bytes.Length;
                using (Stream stream = request.GetRequestStream()) stream.Write(bytes, 0, bytes.Length);
                string answer;
                using (WebResponse response = request.GetResponse())
                using (StreamReader reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
                    answer = reader.ReadToEnd();
                // Anything the site asked for, such as resuming after the spools were checked.
                try
                {
                    Dictionary<string, object> reply = new JavaScriptSerializer().DeserializeObject(answer) as Dictionary<string, object>;
                    object listed;
                    object[] asked = reply != null && reply.TryGetValue("commands", out listed) ? listed as object[] : null;
                    if (asked != null)
                    {
                        foreach (object item in asked)
                        {
                            Dictionary<string, object> command = item as Dictionary<string, object>;
                            object printer, name, temp;
                            if (command != null && command.TryGetValue("printer", out printer) && command.TryGetValue("command", out name))
                            {
                                string what = Convert.ToString(name);
                                // heat carries its temperature: passed on as "heat:220".
                                if (what == "heat")
                                {
                                    if (!command.TryGetValue("temp", out temp)) continue;
                                    what = "heat:" + Convert.ToInt32(temp);
                                }
                                onCommand(Convert.ToString(printer), what);
                            }
                        }
                    }
                }
                catch
                {
                    // An answer without commands.
                }
                lastSent = payload;
                Unlinked = false;
                Status = "Sent to HueJob at " + DateTime.Now.ToString("HH:mm:ss");
            }
            catch (WebException e)
            {
                HttpWebResponse response = e.Response as HttpWebResponse;
                int code = response != null ? (int)response.StatusCode : 0;
                if (code == 401)
                {
                    Unlinked = true;
                    Status = "HueJob no longer knows this helper. Link it again.";
                }
                else if (code != 429)
                {
                    Status = "Could not reach HueJob: " + e.Message;
                }
            }
        }
    }

    /** The swap notes HueJob kept when a 3MF was downloaded, fetched with the helper key. */
    static class SavedNotes
    {
        public static List<string> Fetch(Settings settings, string printerId, out string name)
        {
            name = "";
            if (settings.LocalOnly || string.IsNullOrEmpty(settings.Url) || string.IsNullOrEmpty(settings.Key)) return null;
            HttpWebRequest request = (HttpWebRequest)WebRequest.Create(settings.Url.TrimEnd('/') + "/api/huejob/printer/relay/notes");
            request.Method = "GET";
            request.Headers["Authorization"] = "Bearer " + settings.Key;
            request.Timeout = 15000;
            request.UserAgent = "HueJobPrinterHelper/1.0";
            string answer;
            using (WebResponse response = request.GetResponse())
            using (StreamReader reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
                answer = reader.ReadToEnd();
            Dictionary<string, object> reply = new JavaScriptSerializer().DeserializeObject(answer) as Dictionary<string, object>;
            object all;
            Dictionary<string, object> notes = reply != null && reply.TryGetValue("notes", out all) ? all as Dictionary<string, object> : null;
            if (notes == null) return null;
            object found;
            if (!notes.TryGetValue(printerId, out found) && !notes.TryGetValue("*", out found)) return null;
            Dictionary<string, object> chosen = found as Dictionary<string, object>;
            if (chosen == null) return null;
            object value;
            name = chosen.TryGetValue("name", out value) ? Convert.ToString(value) : "the 3MF";
            // Back into the lines of a swap sheet, which the rest of the helper reads.
            List<string> lines = new List<string>();
            lines.Add("Load the AMS before printing:");
            object load;
            if (chosen.TryGetValue("load", out load) && load is object[])
                foreach (object line in (object[])load) lines.Add("  " + Convert.ToString(line));
            object pauses;
            if (chosen.TryGetValue("pauses", out pauses) && pauses is object[])
            {
                foreach (object p in (object[])pauses)
                {
                    Dictionary<string, object> pause = p as Dictionary<string, object>;
                    if (pause == null) continue;
                    lines.Add("");
                    lines.Add(string.Format(System.Globalization.CultureInfo.InvariantCulture, "Pause {0} at {1:0.00} mm (layer {2}):",
                        Convert.ToInt32(pause["number"]), Convert.ToDouble(pause["z"]), Convert.ToInt32(pause["layer"])));
                    object pauseLines;
                    if (pause.TryGetValue("lines", out pauseLines) && pauseLines is object[])
                        foreach (object line in (object[])pauseLines) lines.Add("  " + Convert.ToString(line));
                }
            }
            return lines;
        }
    }

    // ---- Windows --------------------------------------------------------------------

    class PrinterDialog : Form
    {
        readonly TextBox name = new TextBox();
        readonly TextBox ip = new TextBox();
        readonly TextBox serial = new TextBox();
        readonly TextBox code = new TextBox();
        readonly CheckBox skipPlate = new CheckBox();
        public PrinterSettings Result;
        readonly PrinterSettings editing;

        public PrinterDialog(PrinterSettings existing)
        {
            editing = existing;
            Text = existing == null ? "Add a printer" : "Edit printer";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(420, 356);

            Label where = new Label();
            where.Text = "On the printer's screen: Settings > Network (WLAN) shows the IP address and the LAN access code; Settings > Device shows the serial number.";
            where.SetBounds(12, 10, 396, 46);
            Controls.Add(where);
            AddField("Name (any name you like)", name, 60);
            AddField("IP address", ip, 112);
            AddField("Serial number", serial, 164);
            AddField(existing == null ? "LAN access code" : "LAN access code (leave empty to keep it)", code, 216);
            code.UseSystemPasswordChar = true;
            skipPlate.Text = "Carry on when there is no plate marker";
            skipPlate.SetBounds(12, 264, 396, 22);
            skipPlate.Visible = HelperBuild.CanControl;
            Controls.Add(skipPlate);
            Label skipNote = new Label();
            skipNote.Text = "Resumes by itself at the start, with no alarm.";
            skipNote.SetBounds(30, 286, 378, 18);
            skipNote.Tag = "dim";
            skipNote.Visible = HelperBuild.CanControl;
            Controls.Add(skipNote);
            if (existing != null)
            {
                name.Text = existing.Name;
                ip.Text = existing.Ip;
                serial.Text = existing.Serial;
                skipPlate.Checked = existing.SkipPlate;
            }
            else name.Text = "My printer";

            Button ok = new Button();
            ok.Text = "Save";
            ok.SetBounds(232, 318, 84, 28);
            ok.Click += delegate { Accept(); };
            Button cancel = new Button();
            cancel.Text = "Cancel";
            cancel.DialogResult = DialogResult.Cancel;
            cancel.SetBounds(324, 318, 84, 28);
            Controls.Add(ok);
            Controls.Add(cancel);
            AcceptButton = ok;
            CancelButton = cancel;
            ok.Tag = "primary";
            where.Tag = "dim";
            Theme.Apply(this);
        }

        void AddField(string label, TextBox box, int top)
        {
            Label caption = new Label();
            caption.Text = label;
            caption.SetBounds(12, top, 396, 18);
            box.SetBounds(12, top + 20, 396, 24);
            Controls.Add(caption);
            Controls.Add(box);
        }

        void Accept()
        {
            string s = serial.Text.Trim().ToUpperInvariant();
            string address = ip.Text.Trim();
            string access = code.Text.Trim();
            if (access.Length == 0 && editing != null && editing.Serial == s) access = editing.AccessCode;
            if (address.Length == 0 || s.Length == 0 || access.Length == 0)
            {
                MessageBox.Show(this, "The IP address, serial number and access code are all needed.", Text);
                return;
            }
            foreach (char c in s)
            {
                if (!char.IsLetterOrDigit(c))
                {
                    MessageBox.Show(this, "The serial number has letters and numbers only.", Text);
                    return;
                }
            }
            Result = new PrinterSettings();
            Result.Id = s;
            Result.Name = name.Text.Trim().Length > 0 ? name.Text.Trim() : s;
            Result.Ip = address;
            Result.Serial = s;
            Result.AccessCode = access;
            Result.SkipPlate = skipPlate.Checked;
            DialogResult = DialogResult.OK;
            Close();
        }
    }

    class LinkDialog : Form
    {
        readonly TextBox code = new TextBox();
        public string Url;
        public string Key;

        public LinkDialog()
        {
            Text = "Link to HueJob";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(440, 160);
            Label help = new Label();
            help.Text = "In HueJob, open Printer and press \"Link a helper\". Copy the setup code it shows and paste it here.";
            help.SetBounds(12, 10, 416, 36);
            Controls.Add(help);
            code.SetBounds(12, 56, 416, 24);
            Controls.Add(code);
            Button ok = new Button();
            ok.Text = "Link";
            ok.SetBounds(252, 116, 84, 28);
            ok.Click += delegate { Accept(); };
            Button cancel = new Button();
            cancel.Text = "Cancel";
            cancel.DialogResult = DialogResult.Cancel;
            cancel.SetBounds(344, 116, 84, 28);
            Controls.Add(ok);
            Controls.Add(cancel);
            AcceptButton = ok;
            CancelButton = cancel;
            ok.Tag = "primary";
            Theme.Apply(this);
        }

        void Accept()
        {
            try
            {
                string text = Encoding.UTF8.GetString(Convert.FromBase64String(code.Text.Trim()));
                Dictionary<string, object> setup = new JavaScriptSerializer().DeserializeObject(text) as Dictionary<string, object>;
                object url, key;
                if (setup == null || !setup.TryGetValue("url", out url) || !setup.TryGetValue("key", out key))
                    throw new Exception();
                Url = Convert.ToString(url).TrimEnd('/');
                Key = Convert.ToString(key);
                if (!Url.StartsWith("http") || Key.Length < 20) throw new Exception();
                DialogResult = DialogResult.OK;
                Close();
            }
            catch
            {
                MessageBox.Show(this, "That is not a HueJob setup code. Copy it again from the Printer panel.", Text);
            }
        }
    }


    /**
     * The print files in one folder, newest first, with a search box. A sliced file (.gcode.3mf)
     * prints from here; a project (.3mf) is sliced here by Bambu Studio's command line, one file or
     * many at once, into a sliced file beside it.
     */
    class FilesPanel : Panel
    {
        const string DefaultStudio = @"C:\Program Files\Bambu Studio\bambu-studio.exe";

        readonly Func<Settings> settings;
        readonly Action save;
        readonly Action<string> print;
        readonly Label folderText = new Label();
        readonly TextBox search = new TextBox();
        readonly ListView list = new ListView();
        readonly Label status = new Label();
        readonly Button printButton = Theme.MakeButton("Print", true);
        readonly Button sliceButton = Theme.MakeButton("Slice", false);
        readonly System.Windows.Forms.Timer refreshSoon = new System.Windows.Forms.Timer();
        FileSystemWatcher watch;
        /** What is happening to each project being sliced, by full path. */
        readonly Dictionary<string, string> states = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        readonly Queue<string> toSlice = new Queue<string>();
        bool slicing;
        /** The last slicing result, shown until the next click in the list. */
        string said;

        public FilesPanel(Func<Settings> settings, Action save, Action<string> print)
        {
            this.settings = settings;
            this.save = save;
            this.print = print;
            Dock = DockStyle.Left;
            Width = 330;
            BackColor = Theme.Panel;
            Padding = new Padding(14, 14, 14, 10);
            Paint += delegate (object sender, PaintEventArgs e)
            {
                using (Pen line = new Pen(Theme.Line)) e.Graphics.DrawLine(line, Width - 1, 0, Width - 1, Height);
            };

            Label title = new Label();
            title.Text = "FILES";
            title.Font = Theme.SmallBold;
            title.Tag = "keep";
            title.ForeColor = Theme.Accent;
            title.Dock = DockStyle.Top;
            title.Height = 22;

            Panel folderRow = new Panel();
            folderRow.Dock = DockStyle.Top;
            folderRow.Height = 30;
            Button choose = Theme.MakeButton("Folder…", false);
            choose.Dock = DockStyle.Right;
            choose.Width = 80;
            choose.Click += delegate { ChooseFolder(); };
            folderText.Tag = "dim";
            folderText.AutoEllipsis = true;
            folderText.Dock = DockStyle.Fill;
            folderText.TextAlign = ContentAlignment.MiddleLeft;
            folderText.Cursor = Cursors.Hand;
            folderText.Click += delegate { OpenFolder(); };
            folderRow.Controls.Add(folderText);
            folderRow.Controls.Add(choose);

            search.Dock = DockStyle.Top;
            search.Font = Theme.Mono;
            search.TextChanged += delegate { Fill(); };
            Label searchHint = new Label();
            searchHint.Text = "Search";
            searchHint.Tag = "dim";
            searchHint.Font = Theme.Small;
            searchHint.Dock = DockStyle.Top;
            searchHint.Height = 18;
            searchHint.TextAlign = ContentAlignment.BottomLeft;

            list.Dock = DockStyle.Fill;
            list.View = View.Details;
            list.FullRowSelect = true;
            list.MultiSelect = true;
            list.HideSelection = false;
            // No header row: Windows draws it white whatever the theme.
            list.HeaderStyle = ColumnHeaderStyle.None;
            list.BorderStyle = BorderStyle.None;
            list.BackColor = Theme.Bg;
            list.ForeColor = Theme.Fg;
            list.Font = Theme.Small;
            list.Columns.Add("Name", 160);
            list.Columns.Add("Changed", 56);
            list.Columns.Add("", 66);
            list.SelectedIndexChanged += delegate { ShowButtons(); };
            list.MouseDown += delegate { said = null; };
            list.DoubleClick += delegate { Use(); };
            list.Resize += delegate { list.Columns[0].Width = Math.Max(100, list.ClientSize.Width - 126); };
            new ToolTip().SetToolTip(list, "Double-click a sliced file to print it, or a project to slice it.");

            Panel buttons = new Panel();
            buttons.Dock = DockStyle.Bottom;
            buttons.Height = 38;
            buttons.Padding = new Padding(0, 6, 0, 0);
            printButton.Dock = DockStyle.Left;
            printButton.Width = 140;
            printButton.Click += delegate { Use(); };
            sliceButton.Dock = DockStyle.Right;
            sliceButton.Width = 140;
            sliceButton.Click += delegate { SliceChosen(); };
            new ToolTip().SetToolTip(sliceButton, "Slices the chosen projects with Bambu Studio, every plate, each into a .gcode.3mf beside it.");
            buttons.Controls.Add(printButton);
            buttons.Controls.Add(sliceButton);

            status.Dock = DockStyle.Bottom;
            status.Height = 34;
            status.Tag = "dim";
            status.Font = Theme.Small;
            status.TextAlign = ContentAlignment.MiddleLeft;

            Panel gap = new Panel();
            gap.Dock = DockStyle.Top;
            gap.Height = 8;

            // Docked in reverse: the list fills what the rest leave.
            Controls.Add(list);
            Controls.Add(gap);
            Controls.Add(search);
            Controls.Add(searchHint);
            Controls.Add(folderRow);
            Controls.Add(title);
            Controls.Add(status);
            Controls.Add(buttons);

            refreshSoon.Interval = 800;
            refreshSoon.Tick += delegate
            {
                refreshSoon.Stop();
                Fill();
            };
            StartWatching();
            Fill();
            // The window's theme is put on after this panel is built; dim the buttons again then.
            HandleCreated += delegate { ShowButtons(); };
        }

        public string Folder
        {
            get
            {
                Settings s = settings();
                if (!string.IsNullOrEmpty(s.FilesFolder) && Directory.Exists(s.FilesFolder)) return s.FilesFolder;
                if (!string.IsNullOrEmpty(s.WatchFolder) && Directory.Exists(s.WatchFolder)) return s.WatchFolder;
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            }
        }

        void ChooseFolder()
        {
            using (FolderBrowserDialog pick = new FolderBrowserDialog())
            {
                pick.Description = "The folder to list print files from";
                pick.SelectedPath = Folder;
                if (pick.ShowDialog(FindForm()) != DialogResult.OK) return;
                settings().FilesFolder = pick.SelectedPath;
            }
            save();
            StartWatching();
            Fill();
        }

        void OpenFolder()
        {
            try { System.Diagnostics.Process.Start("explorer.exe", "\"" + Folder + "\""); } catch { }
        }

        void StartWatching()
        {
            if (watch != null)
            {
                watch.EnableRaisingEvents = false;
                watch.Dispose();
                watch = null;
            }
            // The folder by name; the whole path is in its tooltip.
            folderText.Text = Path.GetFileName(Folder.TrimEnd(Path.DirectorySeparatorChar)) + " folder";
            new ToolTip().SetToolTip(folderText, Folder + " (click to open)");
            try
            {
                watch = new FileSystemWatcher(Folder, "*.3mf");
                watch.NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite;
                FileSystemEventHandler changed = delegate { Later(); };
                watch.Created += changed;
                watch.Changed += changed;
                watch.Deleted += changed;
                watch.Renamed += delegate { Later(); };
                watch.EnableRaisingEvents = true;
            }
            catch
            {
                watch = null;
            }
        }

        void Later()
        {
            if (IsDisposed) return;
            try { BeginInvoke(new Action(delegate { refreshSoon.Stop(); refreshSoon.Start(); })); } catch { }
        }

        static bool IsSliced(string path)
        {
            return path.EndsWith(".gcode.3mf", StringComparison.OrdinalIgnoreCase);
        }

        /** The sliced file a project slices into. */
        static string SlicedPath(string project)
        {
            return Path.Combine(Path.GetDirectoryName(project), Path.GetFileNameWithoutExtension(project) + ".gcode.3mf");
        }

        static string When(DateTime time)
        {
            return time.Date == DateTime.Today ? time.ToString("HH:mm") : time.ToString("d MMM");
        }

        void Fill()
        {
            HashSet<string> chosen = new HashSet<string>(list.SelectedItems.Cast<ListViewItem>().Select(item => (string)item.Tag), StringComparer.OrdinalIgnoreCase);
            string needle = search.Text.Trim();
            List<FileInfo> files;
            try
            {
                files = new DirectoryInfo(Folder).GetFiles("*.3mf")
                    .Where(file => needle.Length == 0 || file.Name.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0)
                    .OrderByDescending(file => file.LastWriteTime)
                    .Take(500)
                    .ToList();
            }
            catch
            {
                files = new List<FileInfo>();
            }
            list.BeginUpdate();
            list.Items.Clear();
            foreach (FileInfo file in files)
            {
                string state;
                bool sliced = IsSliced(file.FullName);
                if (!states.TryGetValue(file.FullName, out state)) state = sliced ? "sliced" : "to slice";
                ListViewItem item = new ListViewItem(new[] { file.Name, When(file.LastWriteTime), state });
                item.Tag = file.FullName;
                item.ToolTipText = file.FullName;
                item.ForeColor = sliced ? Theme.Fg : Theme.Dim;
                if (state.StartsWith("failed")) item.ForeColor = Theme.Bad;
                else if (state == "slicing…" || state == "waiting") item.ForeColor = Theme.Accent;
                item.Selected = chosen.Contains(file.FullName);
                list.Items.Add(item);
            }
            list.ShowItemToolTips = true;
            list.EndUpdate();
            ShowButtons();
        }

        List<string> Chosen()
        {
            return list.SelectedItems.Cast<ListViewItem>().Select(item => (string)item.Tag).ToList();
        }

        void ShowButtons()
        {
            List<string> chosen = Chosen();
            printButton.Enabled = chosen.Count == 1 && IsSliced(chosen[0]);
            sliceButton.Enabled = chosen.Any(path => !IsSliced(path));
            sliceButton.Text = chosen.Count(path => !IsSliced(path)) > 1 ? "Slice " + chosen.Count(path => !IsSliced(path)) : "Slice";
            // A flat button keeps its colour when it cannot be pressed; dim it instead.
            foreach (Button button in new[] { printButton, sliceButton })
            {
                bool primary = button == printButton;
                button.BackColor = button.Enabled ? (primary ? Theme.Accent : Theme.Raised) : Theme.Panel;
                button.ForeColor = button.Enabled ? (primary ? Theme.AccentInk : Theme.Fg) : Theme.Dim;
            }
            if (!slicing && toSlice.Count == 0)
            {
                status.Text = said ?? (list.Items.Count == 0 ? "No print files here." : list.Items.Count + " files. Newest first.");
            }
        }

        /** A double-click or Print: print a sliced file, slice a project. */
        void Use()
        {
            List<string> chosen = Chosen();
            if (chosen.Count == 1 && IsSliced(chosen[0])) print(chosen[0]);
            else SliceChosen();
        }

        void SliceChosen()
        {
            List<string> projects = Chosen().Where(path => !IsSliced(path)).ToList();
            if (projects.Count == 0) return;
            if (Studio() == null) return;
            foreach (string project in projects)
            {
                string state;
                if (states.TryGetValue(project, out state) && (state == "waiting" || state == "slicing…")) continue;
                states[project] = "waiting";
                toSlice.Enqueue(project);
            }
            Fill();
            SliceNext();
        }

        /** Bambu Studio, found where it installs or asked for once. */
        string Studio()
        {
            Settings s = settings();
            if (!string.IsNullOrEmpty(s.BambuStudio) && File.Exists(s.BambuStudio)) return s.BambuStudio;
            if (File.Exists(DefaultStudio)) return DefaultStudio;
            using (OpenFileDialog open = new OpenFileDialog())
            {
                open.Title = "Where is Bambu Studio (bambu-studio.exe)?";
                open.Filter = "Bambu Studio|bambu-studio.exe|Programs (*.exe)|*.exe";
                if (open.ShowDialog(FindForm()) != DialogResult.OK) return null;
                s.BambuStudio = open.FileName;
            }
            save();
            return s.BambuStudio;
        }

        void SliceNext()
        {
            if (slicing || toSlice.Count == 0) return;
            string project = toSlice.Dequeue();
            string studio = Studio();
            if (studio == null)
            {
                states.Remove(project);
                Fill();
                return;
            }
            slicing = true;
            states[project] = "slicing…";
            status.Text = "Slicing " + Path.GetFileName(project) + (toSlice.Count > 0 ? " (" + toSlice.Count + " more after it)" : "");
            Fill();
            Thread worker = new Thread(delegate ()
            {
                string result = Slice(studio, project);
                try
                {
                    BeginInvoke(new Action(delegate
                    {
                        slicing = false;
                        if (result == null) states.Remove(project);
                        else states[project] = "failed";
                        if (result != null)
                        {
                            said = Path.GetFileName(project) + ": " + result;
                            new ToolTip().SetToolTip(status, said);
                        }
                        else if (said == null || !said.Contains(": ")) said = "Sliced. The .gcode.3mf files are ready to print.";
                        Fill();
                        SliceNext();
                    }));
                }
                catch { }
            });
            worker.IsBackground = true;
            worker.Start();
        }

        /** Slices every plate of a project into a .gcode.3mf beside it. Null when it worked, else why not. */
        static string Slice(string studio, string project)
        {
            string work = Path.Combine(Path.GetTempPath(), "HueJobSlice", Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(work);
                const string output = "sliced.gcode.3mf";
                System.Diagnostics.ProcessStartInfo start = new System.Diagnostics.ProcessStartInfo(studio,
                    "--slice 0 --outputdir \"" + work + "\" --export-3mf " + output + " \"" + project + "\"");
                start.UseShellExecute = false;
                start.CreateNoWindow = true;
                start.WorkingDirectory = work;
                using (System.Diagnostics.Process process = System.Diagnostics.Process.Start(start))
                {
                    if (!process.WaitForExit(20 * 60 * 1000))
                    {
                        try { process.Kill(); } catch { }
                        return "Bambu Studio took more than 20 minutes";
                    }
                }
                string made = Path.Combine(work, output);
                if (!File.Exists(made))
                {
                    string why = "Bambu Studio did not slice it";
                    try
                    {
                        string report = File.ReadAllText(Path.Combine(work, "result.json"));
                        System.Text.RegularExpressions.Match match = System.Text.RegularExpressions.Regex.Match(report, "\"error_string\"\\s*:\\s*\"([^\"]*)\"");
                        if (match.Success && match.Groups[1].Value.Length > 0) why += ": " + match.Groups[1].Value;
                    }
                    catch { }
                    return why;
                }
                File.Copy(made, SlicedPath(project), true);
                return null;
            }
            catch (Exception error)
            {
                return error.Message;
            }
            finally
            {
                try { Directory.Delete(work, true); } catch { }
            }
        }
    }

    class MainForm : Form
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string RunName = "HueJobPrinterHelper";
        static readonly int[] RepeatChoices = { 0, 15, 30, 60, 120 };

        Settings settings = Settings.Load();
        readonly object linksGate = new object();
        List<PrinterLink> links = new List<PrinterLink>();
        readonly HueJobLink hueJob;
        readonly NotifyIcon tray = new NotifyIcon();
        bool quitting;
        bool toldAboutTray;

        // The window's parts.
        readonly Label linked = new Label();
        readonly Label footer = new Label();
        readonly FlowLayoutPanel cards = new FlowLayoutPanel();
        readonly Label empty = new Label();
        readonly Panel side = new Panel();
        readonly ToggleSwitch alarmsOn = new ToggleSwitch();
        readonly ComboBox alarmSound = new ComboBox();
        readonly ComboBox finishSound = new ComboBox();
        readonly Slider volume = new Slider();
        readonly Label volumeText = new Label();
        readonly ComboBox repeat = new ComboBox();
        readonly ToggleSwitch checkAms = new ToggleSwitch();
        readonly ToggleSwitch pauseAtStart = new ToggleSwitch();
        readonly ToggleSwitch autoConfirm = new ToggleSwitch();
        readonly Label watchText = new Label();
        FilesPanel files;
        readonly ToggleSwitch showFiles = new ToggleSwitch();
        FileSystemWatcher folderWatch;
        readonly Dictionary<string, DateTime> noticed = new Dictionary<string, DateTime>();
        bool printPromptOpen;
        readonly System.Windows.Forms.Timer updateTimer = new System.Windows.Forms.Timer();
        readonly ToggleSwitch offerTests = new ToggleSwitch();
        bool updateBusy;
        readonly ToggleSwitch localOnly = new ToggleSwitch();
        readonly ToggleSwitch startWithWindows = new ToggleSwitch();
        bool loadingChoices;

        // The alarm and the AMS check.
        readonly LocalAlarm alarm = new LocalAlarm();
        readonly AmsGate amsGate = new AmsGate();
        readonly CheckForm alarmForm = new CheckForm();
        Dictionary<string, GateState> gates = new Dictionary<string, GateState>();
        volatile Dictionary<string, Dictionary<string, object>> gateSnapshots = new Dictionary<string, Dictionary<string, object>>();
        readonly System.Collections.Concurrent.ConcurrentQueue<KeyValuePair<string, string>> commands =
            new System.Collections.Concurrent.ConcurrentQueue<KeyValuePair<string, string>>();
        DateTime alarmPlayed = DateTime.MinValue;

        class SoundItem
        {
            public string Id;
            public string Label;
            public override string ToString() { return Label; }
        }

        public MainForm(bool startHidden)
        {
            Text = "HueJob printer helper";
            ClientSize = new Size(1000, 700);
            MinimumSize = new Size(820, 560);
            StartPosition = FormStartPosition.CenterScreen;
            PlaceWindow();
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            // The printers, as cards. Docked last, so it fills what is left.
            cards.Dock = DockStyle.Fill;
            cards.FlowDirection = FlowDirection.TopDown;
            cards.WrapContents = false;
            cards.AutoScroll = true;
            cards.Padding = new Padding(20, 20, 20, 8);
            cards.BackColor = Theme.Bg;
            cards.Resize += delegate { SizeCards(); };
            empty.Text = "No printers yet. Press \"+ Add printer\" and give it the IP address, serial number and LAN access code from the printer's screen.";
            empty.AutoSize = false;
            empty.Tag = "dim";
            empty.Size = new Size(520, 60);
            Controls.Add(cards);

            BuildSide();
            StartWatching();
            // The first look for a newer helper comes shortly after starting, then every six hours.
            updateTimer.Interval = 20 * 1000;
            updateTimer.Tick += delegate
            {
                updateTimer.Interval = 6 * 60 * 60 * 1000;
                CheckForUpdate(false);
            };
            updateTimer.Start();
            Controls.Add(side);
            if (HelperBuild.CanControl)
            {
                files = new FilesPanel(delegate { return settings; }, Save, delegate (string path) { PrintFile(null, path); });
                files.Visible = settings.ShowFiles;
                Controls.Add(files);
            }
            Controls.Add(BuildHeader());

            footer.Dock = DockStyle.Bottom;
            footer.Height = 28;
            footer.Padding = new Padding(20, 0, 20, 0);
            footer.TextAlign = ContentAlignment.MiddleLeft;
            footer.BackColor = Theme.Panel;
            footer.Tag = "dim";
            footer.Font = Theme.Small;
            Controls.Add(footer);

            Theme.Apply(this);
            footer.ForeColor = Theme.Dim;

            tray.Icon = Icon;
            tray.Text = "HueJob printer helper";
            tray.Visible = true;
            ContextMenu menu = new ContextMenu();
            menu.MenuItems.Add("Open", delegate { ShowWindow(); });
            menu.MenuItems.Add("Quit", delegate { Quit(); });
            tray.ContextMenu = menu;
            tray.DoubleClick += delegate { ShowWindow(); };

            alarmForm.ResumeClicked += delegate { Confirm(alarmForm.PrinterId); };
            alarmForm.LoadedClicked += delegate { RollsLoaded(alarmForm.PrinterId); };
            alarmForm.StopClicked += delegate
            {
                alarm.Acknowledge();
                alarmForm.Hide();
            };

            hueJob = new HueJobLink(delegate { return settings; }, Snapshots,
                delegate (string printer, string command) { commands.Enqueue(new KeyValuePair<string, string>(printer, command)); });
            hueJob.Start();
            PrinterLink.SavedNotes = delegate (string printerId, out string name) { return SavedNotes.Fetch(settings, printerId, out name); };
            StartLinks();
            RebuildCards();

            System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
            timer.Interval = 1000;
            timer.Tick += delegate { Tick(); };
            timer.Start();

            if (startHidden)
            {
                WindowState = FormWindowState.Minimized;
                ShowInTaskbar = false;
                Load += delegate { Hide(); };
            }
        }

        // ---- building the window

        Control BuildHeader()
        {
            Panel header = new Panel();
            header.Dock = DockStyle.Top;
            header.Height = 72;
            header.BackColor = Theme.Panel;
            header.Paint += delegate (object sender, PaintEventArgs e)
            {
                using (Pen line = new Pen(Theme.Line)) e.Graphics.DrawLine(line, 0, header.Height - 1, header.Width, header.Height - 1);
                using (SolidBrush accent = new SolidBrush(Theme.Accent)) e.Graphics.FillRectangle(accent, 0, 0, header.Width, 2);
            };
            PictureBox logo = new PictureBox();
            logo.SetBounds(20, 18, 36, 36);
            logo.SizeMode = PictureBoxSizeMode.Zoom;
            try { logo.Image = new Icon(Icon, 48, 48).ToBitmap(); } catch { }
            header.Controls.Add(logo);
            Label title = new Label();
            title.Text = "HUEJOB PRINTER HELPER";
            title.Font = Theme.Title;
            title.AutoSize = true;
            title.Location = new Point(66, 14);
            header.Controls.Add(title);
            linked.AutoSize = false;
            linked.SetBounds(68, 40, 560, 20);
            linked.Tag = "keep";
            linked.Font = Theme.Small;
            header.Controls.Add(linked);

            Button add = Theme.MakeButton("+ Add printer", true);
            add.Size = new Size(150, 34);
            add.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            add.Click += delegate { AddPrinter(); };
            Button link = Theme.MakeButton("Link to HueJob…", false);
            link.Size = new Size(160, 34);
            link.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            link.Click += delegate { Link(); };
            header.Controls.Add(add);
            header.Controls.Add(link);
            header.Resize += delegate
            {
                add.Location = new Point(header.Width - 20 - add.Width, 19);
                link.Location = new Point(add.Left - 10 - link.Width, 19);
                linked.Width = Math.Max(200, link.Left - 80);
            };
            return header;
        }

        void BuildSide()
        {
            side.Dock = DockStyle.Right;
            side.Width = 340;
            side.BackColor = Theme.Panel;
            side.AutoScroll = true;
            side.Paint += delegate (object sender, PaintEventArgs e)
            {
                using (Pen line = new Pen(Theme.Line)) e.Graphics.DrawLine(line, 0, 0, 0, side.Height);
            };
            const int x = 20;
            const int w = 290;
            int y = 18;

            y = Section("ALARM ON THIS PC", y);
            alarmsOn.Text = "Sound the alarm here for swaps, problems and finished prints";
            y = Toggle(alarmsOn, settings.AlarmsOn, x, y, w, delegate { settings.AlarmsOn = alarmsOn.Checked; Save(); });
            y = SoundRow("Sound for a swap", alarmSound, false, x, y + 4, w);
            y = SoundRow("When a print finishes", finishSound, true, x, y + 4, w);

            Label volumeLabel = SideLabel("Volume", x, y + 6, 80);
            volumeText.Text = settings.Volume.ToString();
            volumeText.SetBounds(x + w - 40, y + 6, 40, 18);
            volumeText.TextAlign = ContentAlignment.TopRight;
            side.Controls.Add(volumeText);
            volume.SetBounds(x, y + 26, w, 24);
            volume.Value = settings.Volume;
            volume.ValueChanged += delegate
            {
                settings.Volume = volume.Value;
                volumeText.Text = volume.Value.ToString();
                Save();
            };
            side.Controls.Add(volume);
            y += 58;

            SideLabel("Repeat until stopped", x, y, w);
            repeat.DropDownStyle = ComboBoxStyle.DropDownList;
            foreach (int seconds in RepeatChoices) repeat.Items.Add(seconds == 0 ? "Once" : "Every " + seconds + " s");
            repeat.SelectedIndex = Math.Max(0, Array.IndexOf(RepeatChoices, settings.RepeatSeconds));
            repeat.SetBounds(x, y + 20, w, 24);
            repeat.SelectedIndexChanged += delegate
            {
                settings.RepeatSeconds = RepeatChoices[Math.Max(0, repeat.SelectedIndex)];
                Save();
            };
            side.Controls.Add(repeat);
            y += 54;

            Button folder = Theme.MakeButton("Sounds folder…", false);
            folder.SetBounds(x, y, (w - 8) / 2, 30);
            folder.Click += delegate
            {
                try
                {
                    Directory.CreateDirectory(Sounds.LocalFolder);
                    System.Diagnostics.Process.Start("explorer.exe", "\"" + Sounds.LocalFolder + "\"");
                }
                catch (Exception e) { MessageBox.Show(this, "Could not open it: " + e.Message, Text); }
            };
            new ToolTip().SetToolTip(folder, "MP3 or WAV files put here can be picked as sounds on this PC. Press Rescan after adding some.");
            side.Controls.Add(folder);
            Button rescan = Theme.MakeButton("Rescan", false);
            rescan.SetBounds(x + (w + 8) / 2, y, (w - 8) / 2, 30);
            rescan.Click += delegate
            {
                Sounds.Refresh();
                FillSounds(alarmSound, false);
                FillSounds(finishSound, true);
            };
            side.Controls.Add(rescan);
            y += 48;

            y = Section("AMS CHECK", y);
            checkAms.Text = "Check the AMS against the print's swap sheet, before printing and at every pause";
            y = Toggle(checkAms, settings.CheckAms, x, y, w, delegate { settings.CheckAms = checkAms.Checked; Save(); });
            if (HelperBuild.CanControl)
            {
                pauseAtStart.Text = "Pause before the first layer when a slot does not match the swap sheet";
                y = Toggle(pauseAtStart, settings.PauseAtStart, x, y + 6, w, delegate { settings.PauseAtStart = pauseAtStart.Checked; Save(); });
                autoConfirm.Text = "Resume by itself (after " + AmsGate.AutoSeconds + " s) when every slot matches";
                y = Toggle(autoConfirm, settings.AutoConfirm, x, y + 6, w, delegate { settings.AutoConfirm = autoConfirm.Checked; Save(); });
            }
            else
            {
                Label listen = SideLabel("This helper only listens: it never pauses or resumes the printer. Resume on the printer or in Bambu Handy.", x, y + 6, w);
                listen.Font = Theme.Small;
                listen.Height = Theme.Text(null, listen.Text, listen.Font, Color.Empty, 0, 0, w) + 4;
                y = listen.Bottom;
            }
            Label how = SideLabel("Bambu spools are read from their tags. Other spools match by the colour set for the slot on the printer. The AMS does not read tags while paused: a slot counts as swapped once its spool is pulled out and filament fed back in, or when you confirm.", x, y + 6, w);
            how.Font = Theme.Small;
            how.Height = Theme.Text(null, how.Text, how.Font, Color.Empty, 0, 0, w) + 4;
            y = how.Bottom + 12;

            if (HelperBuild.CanControl)
            {
                y = Section("SENDING PRINTS", y);
                showFiles.Text = "Show the files panel: print or slice the files in a folder, newest first";
                y = Toggle(showFiles, settings.ShowFiles, x, y, w, delegate
                {
                    settings.ShowFiles = showFiles.Checked;
                    if (files != null) files.Visible = showFiles.Checked;
                    Save();
                }) + 6;
                Label sendHow = SideLabel("Drop a sliced file (.gcode.3mf) on a printer, or use Print a file. A watched folder offers each file Bambu Studio exports into it.", x, y, w);
                sendHow.Font = Theme.Small;
                sendHow.Height = Theme.Text(null, sendHow.Text, sendHow.Font, Color.Empty, 0, 0, w) + 4;
                y = sendHow.Bottom + 6;
                watchText.Tag = "dim";
                watchText.AutoEllipsis = true;
                watchText.SetBounds(x, y, w, 18);
                side.Controls.Add(watchText);
                ShowWatchFolder();
                Button chooseWatch = Theme.MakeButton("Watch a folder…", false);
                chooseWatch.SetBounds(x, y + 22, (w - 8) / 2, 28);
                chooseWatch.Click += delegate
                {
                    using (FolderBrowserDialog pick = new FolderBrowserDialog())
                    {
                        pick.Description = "A folder to watch for sliced files exported from Bambu Studio";
                        if (Directory.Exists(settings.WatchFolder)) pick.SelectedPath = settings.WatchFolder;
                        if (pick.ShowDialog(this) != DialogResult.OK) return;
                        settings.WatchFolder = pick.SelectedPath;
                    }
                    Save();
                    ShowWatchFolder();
                    StartWatching();
                };
                side.Controls.Add(chooseWatch);
                Button stopWatch = Theme.MakeButton("Stop watching", false);
                stopWatch.SetBounds(chooseWatch.Right + 8, y + 22, (w - 8) / 2, 28);
                stopWatch.Click += delegate
                {
                    settings.WatchFolder = "";
                    Save();
                    ShowWatchFolder();
                    StartWatching();
                };
                side.Controls.Add(stopWatch);
                y = chooseWatch.Bottom + 16;
            }

            y = Section("THIS PC", y);
            localOnly.Text = "Only on this PC: send HueJob nothing";
            y = Toggle(localOnly, settings.LocalOnly, x, y, w, delegate
            {
                settings.LocalOnly = localOnly.Checked;
                Save();
            });
            startWithWindows.Text = "Start with Windows, in the tray";
            y = Toggle(startWithWindows, settings.StartWithWindows, x, y + 6, w, delegate { SetStartWithWindows(startWithWindows.Checked); });
            Button log = Theme.MakeButton("Pause log…", false);
            log.SetBounds(x, y + 8, w, 30);
            log.Click += delegate
            {
                try
                {
                    if (!File.Exists(PauseCodes.LogPath)) PauseCodes.Log("# Every pause and failure the helper sees, with the printer's codes.");
                    System.Diagnostics.Process.Start("notepad.exe", "\"" + PauseCodes.LogPath + "\"");
                }
                catch (Exception e) { MessageBox.Show(this, "Could not open it: " + e.Message, Text); }
            };
            new ToolTip().SetToolTip(log, "Every pause and failure seen, with the printer's codes, for looking up what a pause was.");
            side.Controls.Add(log);
            y = log.Bottom + 12;

            y = Section("UPDATES", y);
            Label version = SideLabel("This is helper " + HelperVersion.Number + ".", x, y, w);
            y = version.Bottom + 4;
            offerTests.Text = "Offer test builds too";
            y = Toggle(offerTests, settings.OfferTestBuilds, x, y, w, delegate { settings.OfferTestBuilds = offerTests.Checked; Save(); });
            Button check = Theme.MakeButton("Check for updates", false);
            check.SetBounds(x, y + 6, w, 30);
            check.Click += delegate { CheckForUpdate(true); };
            side.Controls.Add(check);
            y = check.Bottom + 4;
            Label spacer = new Label();
            spacer.SetBounds(x, y + 10, 10, 10);
            side.Controls.Add(spacer);
        }

        void ShowWatchFolder()
        {
            watchText.Text = string.IsNullOrEmpty(settings.WatchFolder) ? "No folder watched" : "Watching " + settings.WatchFolder;
            new ToolTip().SetToolTip(watchText, watchText.Text);
        }

        int Section(string text, int y)
        {
            Label label = new Label();
            label.Text = text;
            label.Font = Theme.SmallBold;
            label.Tag = "keep";
            label.ForeColor = Theme.Accent;
            label.SetBounds(20, y, 290, 18);
            side.Controls.Add(label);
            return y + 26;
        }

        Label SideLabel(string text, int x, int y, int w)
        {
            Label label = new Label();
            label.Text = text;
            label.Tag = "dim";
            label.SetBounds(x, y, w, 18);
            side.Controls.Add(label);
            return label;
        }

        int Toggle(ToggleSwitch toggle, bool on, int x, int y, int w, EventHandler changed)
        {
            toggle.Checked = on;
            toggle.SetBounds(x, y, w, 22);
            toggle.Font = Theme.Mono;
            toggle.Fit();
            toggle.CheckedChanged += changed;
            side.Controls.Add(toggle);
            return toggle.Bottom + 4;
        }

        int SoundRow(string label, ComboBox box, bool finish, int x, int y, int w)
        {
            SideLabel(label, x, y, w);
            box.DropDownStyle = ComboBoxStyle.DropDownList;
            box.SetBounds(x, y + 20, w - 78, 24);
            Theme.Combo(box);
            side.Controls.Add(box);
            FillSounds(box, finish);
            box.SelectedIndexChanged += delegate { PickSound(box, finish); };
            Button test = Theme.MakeButton("Test", false);
            test.SetBounds(x + w - 70, y + 19, 70, 26);
            test.Click += delegate
            {
                if (finish) Sounds.Play(settings.FinishSound, settings.FinishFile, settings.Volume);
                else Sounds.Play(settings.AlarmSound, settings.AlarmFile, settings.Volume);
            };
            side.Controls.Add(test);
            return y + 52;
        }

        // ---- sounds

        void FillSounds(ComboBox box, bool finish)
        {
            loadingChoices = true;
            box.Items.Clear();
            string current = finish ? settings.FinishSound : settings.AlarmSound;
            string file = finish ? settings.FinishFile : settings.AlarmFile;
            foreach (KeyValuePair<string, string> choice in Sounds.Choices)
            {
                SoundItem item = new SoundItem();
                item.Id = choice.Key;
                item.Label = choice.Value;
                box.Items.Add(item);
                if (item.Id == current) box.SelectedItem = item;
            }
            SoundItem own = new SoundItem();
            own.Id = Sounds.FileSound;
            own.Label = file.Length > 0 ? "A sound file: " + Path.GetFileName(file) : "A sound file…";
            box.Items.Add(own);
            if (current == Sounds.FileSound) box.SelectedItem = own;
            if (box.SelectedIndex < 0 && box.Items.Count > 0)
            {
                box.SelectedIndex = 0;
                SoundItem first = (SoundItem)box.Items[0];
                if (finish) settings.FinishSound = first.Id;
                else settings.AlarmSound = first.Id;
            }
            loadingChoices = false;
        }

        void PickSound(ComboBox box, bool finish)
        {
            if (loadingChoices) return;
            SoundItem item = box.SelectedItem as SoundItem;
            if (item == null) return;
            if (item.Id == Sounds.FileSound)
            {
                using (OpenFileDialog dialog = new OpenFileDialog())
                {
                    dialog.Title = "Choose a sound";
                    dialog.Filter = "Sounds (*.mp3;*.wav;*.wma;*.m4a)|*.mp3;*.wav;*.wma;*.m4a|All files (*.*)|*.*";
                    if (dialog.ShowDialog(this) == DialogResult.OK)
                    {
                        if (finish) settings.FinishFile = dialog.FileName;
                        else settings.AlarmFile = dialog.FileName;
                    }
                    else if ((finish ? settings.FinishFile : settings.AlarmFile).Length == 0)
                    {
                        FillSounds(box, finish);
                        return;
                    }
                }
            }
            if (finish) settings.FinishSound = item.Id;
            else settings.AlarmSound = item.Id;
            Save();
            FillSounds(box, finish);
        }

        // ---- printers

        List<Dictionary<string, object>> Snapshots()
        {
            List<Dictionary<string, object>> states = new List<Dictionary<string, object>>();
            Dictionary<string, Dictionary<string, object>> gate = gateSnapshots;
            lock (linksGate)
            {
                foreach (PrinterLink l in links)
                {
                    Dictionary<string, object> state = l.Snapshot();
                    Dictionary<string, object> held;
                    if (gate.TryGetValue(l.Settings.Id, out held) && held != null) state["gate"] = held;
                    states.Add(state);
                }
            }
            return states;
        }

        void StartLinks()
        {
            lock (linksGate)
            {
                foreach (PrinterLink l in links) l.Stop();
                links = new List<PrinterLink>();
                foreach (PrinterSettings p in settings.Printers)
                {
                    PrinterLink l = new PrinterLink(p);
                    links.Add(l);
                    l.Start();
                }
            }
        }

        /**
         * Asks the AMS to read each slot's tag in turn, waiting for one to finish before the
         * next: the AMS reads one slot at a time. A slot is given up on after 40 seconds.
         */
        void ReadSlots(string printerId, List<AmsTrayView> trays)
        {
            PrinterLink link = LinkFor(printerId);
            if (link == null)
            {
                MessageBox.Show(this, "The helper could not ask the printer; it is not connected.", "HueJob printer helper");
                return;
            }
            Thread reading = new Thread(delegate ()
            {
                foreach (AmsTrayView tray in trays)
                {
                    if (!link.ReadTag(tray.Unit, tray.Tray)) return;
                    DateTime started = DateTime.UtcNow;
                    bool seenReading = false;
                    while ((DateTime.UtcNow - started).TotalSeconds < 40)
                    {
                        Thread.Sleep(1000);
                        AmsTrayView now = null;
                        PrinterView v = link.View();
                        if (v != null && v.Ams != null)
                            foreach (AmsUnitView unit in v.Ams)
                                foreach (AmsTrayView t in unit.Trays)
                                    if (t.Slot == tray.Slot) now = t;
                        if (now == null) break;
                        if (now.Reading || now.State == 15) { seenReading = true; continue; }
                        if (!now.Empty || seenReading || (DateTime.UtcNow - started).TotalSeconds > 12) break;
                    }
                }
            });
            reading.IsBackground = true;
            reading.Start();
        }

        PrinterLink LinkFor(string id)
        {
            lock (linksGate)
            {
                foreach (PrinterLink l in links) if (l.Settings.Id == id) return l;
            }
            return null;
        }

        void RebuildCards()
        {
            cards.SuspendLayout();
            List<Control> before = new List<Control>();
            foreach (Control control in cards.Controls) before.Add(control);
            cards.Controls.Clear();
            foreach (Control control in before) if (control != empty) control.Dispose();
            if (settings.Printers.Count == 0) cards.Controls.Add(empty);
            foreach (PrinterSettings p in settings.Printers)
            {
                PrinterCard card = new PrinterCard(p);
                PrinterSettings chosen = p;
                card.Edit.Click += delegate { EditPrinter(chosen); };
                card.Remove.Click += delegate { RemovePrinter(chosen); };
                card.Resume.Click += delegate { Confirm(chosen.Id); };
                card.Loaded.Click += delegate { RollsLoaded(chosen.Id); };
                card.PrintFile.Click += delegate { PrintFile(chosen, null); };
                card.FileDropped += file => PrintFile(chosen, file);
                card.ReadTagClicked += tray =>
                {
                    PrinterLink link = LinkFor(chosen.Id);
                    if (link == null || !link.ReadTag(tray.Unit, tray.Tray))
                        MessageBox.Show(this, "The helper could not ask the printer; it is not connected.", "HueJob printer helper");
                };
                card.ReadUnreadClicked += trays => ReadSlots(chosen.Id, trays);
                card.HeatClicked += temp =>
                {
                    PrinterLink link = LinkFor(chosen.Id);
                    if (link == null || !link.Heat(temp))
                        MessageBox.Show(this, "The helper could not ask the printer; it is not connected.", "HueJob printer helper");
                };
                cards.Controls.Add(card);
            }
            cards.ResumeLayout();
            SizeCards();
            Tick();
        }

        void SizeCards()
        {
            int width = cards.ClientSize.Width - cards.Padding.Horizontal - (cards.VerticalScroll.Visible ? 0 : 2);
            foreach (Control control in cards.Controls) if (control is PrinterCard) control.Width = Math.Max(300, width);
            empty.Width = Math.Max(300, width);
        }

        /** Someone confirmed a printer's spools: resume it, or let it start. */
        void Confirm(string printerId)
        {
            PrinterLink link = LinkFor(printerId);
            if (link == null) return;
            amsGate.Confirm(link.View(), link.Send);
            if (alarm.Current != null && alarm.Current.PrinterId == printerId)
            {
                alarm.Acknowledge();
                alarmForm.Hide();
            }
            Tick();
        }

        /** Someone said the rolls a printer's print wants are in: the check counts them, and nothing resumes yet. */
        void RollsLoaded(string printerId)
        {
            PrinterLink link = LinkFor(printerId);
            if (link == null) return;
            amsGate.Loaded(link.View());
            Tick();
        }

        void Tick()
        {
            // Resumes asked for on HueJob's Printer panel.
            KeyValuePair<string, string> command;
            while (commands.TryDequeue(out command))
            {
                if (command.Value == "resume") Confirm(command.Key);
                else if (command.Value == "loaded")
                {
                    PrinterLink told = LinkFor(command.Key);
                    if (told != null) amsGate.Loaded(told.View());
                }
                else if (command.Value == "plateSkipOn" || command.Value == "plateSkipOff")
                {
                    bool on = command.Value == "plateSkipOn";
                    PrinterSettings p = settings.Printers.Find(delegate (PrinterSettings x) { return x.Id == command.Key; });
                    if (p != null && p.SkipPlate != on)
                    {
                        p.SkipPlate = on;
                        Save();
                    }
                }
                else if (command.Value.StartsWith("heat:"))
                {
                    int temp;
                    if (!int.TryParse(command.Value.Substring(5), out temp)) continue;
                    lock (linksGate)
                        foreach (PrinterLink l in links)
                            if (l.Settings.Id == command.Key) l.Heat(temp);
                }
            }

            List<PrinterView> views = new List<PrinterView>();
            Dictionary<string, PrinterLink> byId = new Dictionary<string, PrinterLink>();
            lock (linksGate)
            {
                foreach (PrinterLink l in links)
                {
                    views.Add(l.View());
                    byId[l.Settings.Id] = l;
                }
            }
            Dictionary<string, GateState> nextGates = new Dictionary<string, GateState>();
            Dictionary<string, Dictionary<string, object>> snapshots = new Dictionary<string, Dictionary<string, object>>();
            foreach (PrinterView v in views)
            {
                PrinterLink l = byId[v.Id];
                GateState gate = amsGate.Update(v, settings, l.Settings.SkipPlate, l.Send);
                nextGates[v.Id] = gate;
                AmsHistory.Record(v, gate);
                snapshots[v.Id] = AmsGate.Snapshot(gate);
            }
            gates = nextGates;
            gateSnapshots = snapshots;

            foreach (Control control in cards.Controls)
            {
                PrinterCard card = control as PrinterCard;
                if (card == null) continue;
                PrinterView v = views.Find(delegate (PrinterView x) { return x.Id == card.Printer.Id; });
                PrinterLink l;
                byId.TryGetValue(card.Printer.Id, out l);
                GateState gate;
                gates.TryGetValue(card.Printer.Id, out gate);
                card.Show(v, l != null ? l.StatusLine() : "", gate);
            }

            UpdateAlarm(views);

            linked.Text = settings.LocalOnly
                ? "Only on this PC: watching your printers here and sending HueJob nothing."
                : string.IsNullOrEmpty(settings.Url)
                    ? "Not linked to HueJob yet. Press \"Link to HueJob\" and paste the setup code from its Printer panel."
                    : "Linked to " + settings.Url + ". Your printers show in HueJob's Printer panel.";
            linked.ForeColor = settings.LocalOnly || !string.IsNullOrEmpty(settings.Url) ? Theme.Dim : Theme.Warn;
            footer.Text = hueJob.Status;
        }

        void UpdateAlarm(List<PrinterView> views)
        {
            bool changed = alarm.Update(views, gates);
            Alert current = alarm.Current;
            if (current == null || !settings.AlarmsOn)
            {
                if (alarmForm.Visible) alarmForm.Hide();
                return;
            }
            alarmForm.ShowAlert(current, changed);
            bool finish = current.Kind == "finish";
            if (changed) tray.ShowBalloonTip(8000, current.Heading, current.Text.Length > 0 ? current.Text : " ", finish ? ToolTipIcon.Info : ToolTipIcon.Warning);
            bool again = settings.RepeatSeconds > 0 && (DateTime.UtcNow - alarmPlayed).TotalSeconds >= settings.RepeatSeconds;
            if (changed || again)
            {
                alarmPlayed = DateTime.UtcNow;
                if (finish) Sounds.Play(settings.FinishSound, settings.FinishFile, settings.Volume);
                else Sounds.Play(settings.AlarmSound, settings.AlarmFile, settings.Volume);
            }
        }

        void Save()
        {
            try
            {
                settings.Save();
            }
            catch (Exception e)
            {
                MessageBox.Show(this, "Could not save the settings: " + e.Message, Text);
            }
        }

        void Link()
        {
            using (LinkDialog dialog = new LinkDialog())
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                settings.Url = dialog.Url;
                settings.Key = dialog.Key;
                Save();
                Tick();
            }
        }

        void AddPrinter()
        {
            using (PrinterDialog dialog = new PrinterDialog(null))
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                settings.Printers.RemoveAll(delegate (PrinterSettings p) { return p.Id == dialog.Result.Id; });
                settings.Printers.Add(dialog.Result);
                Save();
                StartLinks();
                RebuildCards();
            }
        }

        /**
         * Sends a sliced file to a printer and starts it: for when Bambu Studio cannot send. With no
         * path it asks for one; with no printer the dialog offers every printer.
         */
        void PrintFile(PrinterSettings chosen, string path)
        {
            if (printPromptOpen) return;
            if (path == null)
            {
                using (OpenFileDialog open = new OpenFileDialog())
                {
                    open.Title = "A sliced file to print";
                    open.Filter = "Sliced Bambu files (*.gcode.3mf)|*.gcode.3mf|All files (*.*)|*.*";
                    if (open.ShowDialog(this) != DialogResult.OK) return;
                    path = open.FileName;
                }
            }
            SlicedFile sliced;
            try { sliced = SlicedFile.Read(path); }
            catch (Exception error)
            {
                MessageBox.Show(this, "That file could not be read: " + error.Message, Text);
                return;
            }
            if (sliced.Plates.Count == 0)
            {
                MessageBox.Show(this, "That file has no sliced plate. In Bambu Studio, slice it and use Export plate sliced file.", Text);
                return;
            }
            PrintChoice choice;
            printPromptOpen = true;
            try
            {
                using (PrintFileDialog dialog = new PrintFileDialog(Path.GetFileName(path), sliced, settings.Printers, chosen,
                    delegate (PrinterSettings p) { PrinterLink l = LinkFor(p.Id); return l == null ? null : l.View(); }, settings))
                {
                    if (dialog.ShowDialog(this) != DialogResult.OK) return;
                    choice = dialog.Choice;
                }
            }
            finally
            {
                printPromptOpen = false;
            }
            Save();
            choice.Path = path;
            try { choice.Sheet = JobReader.SheetIn(File.ReadAllBytes(path)); } catch { choice.Sheet = null; }
            SendPrint(choice, path);
        }

        void SendPrint(PrintChoice choice, string path)
        {
            PrinterSettings chosen = choice.Printer;
            PrinterLink link = LinkFor(chosen.Id);
            if (link == null) { MessageBox.Show(this, "The helper is not connected to " + chosen.Name + ".", Text); return; }
            string name = System.Text.RegularExpressions.Regex.Replace(Path.GetFileName(path), "[^A-Za-z0-9._ -]", "_");
            Form waiting = new Form();
            waiting.Text = Text;
            waiting.FormBorderStyle = FormBorderStyle.FixedDialog;
            waiting.ControlBox = false;
            waiting.StartPosition = FormStartPosition.CenterParent;
            waiting.BackColor = Theme.Bg;
            waiting.ClientSize = new Size(380, 70);
            Label words = new Label();
            words.ForeColor = Theme.Fg;
            words.Font = Theme.Mono;
            words.SetBounds(16, 16, 350, 40);
            words.Text = "Sending " + name + " to " + chosen.Name + "…";
            waiting.Controls.Add(words);
            string failure = null;
            Thread sending = new Thread(delegate ()
            {
                try
                {
                    using (Ftps ftps = new Ftps(chosen.Ip, chosen.AccessCode))
                    using (FileStream file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    {
                        ftps.Put("/" + name, file, delegate (double done)
                        {
                            try { waiting.BeginInvoke((Action)delegate { words.Text = "Sending " + name + "… " + (int)(done * 100) + "%"; }); } catch { }
                        });
                    }
                    try { waiting.BeginInvoke((Action)delegate { words.Text = "Starting the print…"; }); } catch { }
                    // Printers have taken the file by either address; the second is tried when the first starts nothing.
                    foreach (string url in new[] { "file:///sdcard/" + name, "ftp://" + name })
                    {
                        if (!link.StartPrint(name, url, choice)) { failure = "The helper could not reach the printer."; break; }
                        DateTime until = DateTime.UtcNow.AddSeconds(20);
                        while (DateTime.UtcNow < until)
                        {
                            string state = link.State();
                            if (state == "PREPARE" || state == "RUNNING" || state == "SLICING") return;
                            Thread.Sleep(500);
                        }
                    }
                    if (failure == null) failure = "The file is on the printer, but it did not start. Start it from the printer's screen (it is on the SD card).";
                }
                catch (Exception error)
                {
                    failure = error.Message;
                }
                finally
                {
                    try { waiting.BeginInvoke((Action)delegate { waiting.Close(); }); } catch { }
                }
            });
            sending.IsBackground = true;
            waiting.Shown += delegate { sending.Start(); };
            waiting.ShowDialog(this);
            if (failure != null) MessageBox.Show(this, failure, Text);
        }

        /** Watches the chosen folder for sliced files Bambu Studio exports, and offers to print each. */
        void StartWatching()
        {
            if (folderWatch != null)
            {
                folderWatch.EnableRaisingEvents = false;
                folderWatch.Dispose();
                folderWatch = null;
            }
            if (!HelperBuild.CanControl || string.IsNullOrEmpty(settings.WatchFolder) || !Directory.Exists(settings.WatchFolder)) return;
            try
            {
                folderWatch = new FileSystemWatcher(settings.WatchFolder, "*.3mf");
                folderWatch.NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size;
                folderWatch.Created += delegate (object sender, FileSystemEventArgs e) { Noticed(e.FullPath); };
                folderWatch.Changed += delegate (object sender, FileSystemEventArgs e) { Noticed(e.FullPath); };
                folderWatch.Renamed += delegate (object sender, RenamedEventArgs e) { Noticed(e.FullPath); };
                folderWatch.EnableRaisingEvents = true;
            }
            catch
            {
                folderWatch = null;
            }
        }

        /** A file appeared or changed in the watched folder: once it is written, offer to print it. */
        void Noticed(string path)
        {
            if (!path.EndsWith(".gcode.3mf", StringComparison.OrdinalIgnoreCase)) return;
            lock (noticed)
            {
                DateTime last;
                if (noticed.TryGetValue(path, out last) && (DateTime.UtcNow - last).TotalSeconds < 30) return;
                noticed[path] = DateTime.UtcNow;
            }
            Thread waiting = new Thread(delegate ()
            {
                // Bambu Studio writes the file in pieces: wait until its size holds still and it can be opened.
                long size = -1;
                for (int i = 0; i < 60; i++)
                {
                    Thread.Sleep(1000);
                    try
                    {
                        long now = new FileInfo(path).Length;
                        if (now > 0 && now == size)
                        {
                            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)) { }
                            break;
                        }
                        size = now;
                    }
                    catch { size = -1; }
                }
                try
                {
                    BeginInvoke((Action)delegate
                    {
                        if (!File.Exists(path) || printPromptOpen) return;
                        ShowWindow();
                        PrintFile(null, path);
                    });
                }
                catch { }
            });
            waiting.IsBackground = true;
            waiting.Start();
        }

        /** Looks for a newer helper in the background; `asked` when the user pressed Check for updates. */
        void CheckForUpdate(bool asked)
        {
            if (updateBusy) return;
            updateBusy = true;
            // The copy an update replaced may still have been closing when this one started.
            Updater.CleanUp();
            bool tests = settings.OfferTestBuilds;
            Thread checking = new Thread(delegate ()
            {
                Updater.Release release = null;
                string failure = null;
                try { release = Updater.Newer(tests); }
                catch (Exception error) { failure = error.Message; }
                try
                {
                    BeginInvoke((Action)delegate
                    {
                        updateBusy = false;
                        if (failure != null)
                        {
                            if (asked) MessageBox.Show(this, "Could not check for updates: " + failure, Text);
                            return;
                        }
                        if (release == null)
                        {
                            if (asked) MessageBox.Show(this, "This is the newest helper (" + HelperVersion.Number + ").", Text);
                            return;
                        }
                        if (!asked && release.Version == settings.SkippedVersion) return;
                        OfferUpdate(release, asked);
                    });
                }
                catch { updateBusy = false; }
            });
            checking.IsBackground = true;
            checking.Start();
        }

        bool AnyPrinting()
        {
            lock (linksGate)
            {
                foreach (PrinterLink l in links)
                {
                    PrinterView v = l.View();
                    if (v != null && v.Connected && (v.State == "PREPARE" || v.State == "RUNNING" || v.State == "PAUSE")) return true;
                }
            }
            return false;
        }

        void OfferUpdate(Updater.Release release, bool asked)
        {
            // An update restarts the helper, which would drop a print's swap record: never offer it mid-print
            // unless asked, and then say so.
            if (!asked && AnyPrinting())
            {
                updateTimer.Interval = 10 * 60 * 1000;
                return;
            }
            using (Form ask = new Form())
            {
                ask.Text = "Update the helper";
                ask.FormBorderStyle = FormBorderStyle.FixedDialog;
                ask.MaximizeBox = ask.MinimizeBox = false;
                ask.StartPosition = FormStartPosition.CenterParent;
                ask.BackColor = Theme.Bg;
                ask.ForeColor = Theme.Fg;
                ask.Font = Theme.Mono;
                ask.ClientSize = new Size(520, 330);
                Label head = new Label();
                head.Text = "Helper " + release.Version + (release.Test ? " (test build)" : "") + " is out. You have " + HelperVersion.Number + ".";
                head.Font = Theme.Heading;
                head.ForeColor = Theme.Accent;
                head.SetBounds(16, 14, 488, 24);
                ask.Controls.Add(head);
                TextBox notes = new TextBox();
                notes.Multiline = true;
                notes.ReadOnly = true;
                notes.ScrollBars = ScrollBars.Vertical;
                notes.BackColor = Theme.Raised;
                notes.ForeColor = Theme.Fg;
                notes.BorderStyle = BorderStyle.FixedSingle;
                notes.Text = (release.Notes ?? "").Replace("\r\n", "\n").Replace("\n", "\r\n");
                notes.SetBounds(16, 46, 488, 170);
                ask.Controls.Add(notes);
                Label how = new Label();
                how.Text = (AnyPrinting() ? "A printer is printing: updating restarts the helper, which forgets swaps it has seen in this print. " : "") +
                    "The new copy replaces this one and starts by itself; settings stay. It comes from " + Updater.Releases + ".";
                how.ForeColor = Theme.Dim;
                how.Font = Theme.Small;
                how.SetBounds(16, 222, 488, 48);
                ask.Controls.Add(how);
                Button update = Theme.MakeButton("Update and restart", true);
                Button later = Theme.MakeButton("Not now", false);
                Button skip = Theme.MakeButton("Skip this version", false);
                update.SetBounds(ask.ClientSize.Width - 16 - 170, ask.ClientSize.Height - 16 - 32, 170, 32);
                later.SetBounds(update.Left - 8 - 100, update.Top, 100, 32);
                skip.SetBounds(16, update.Top, 160, 32);
                update.DialogResult = DialogResult.OK;
                later.DialogResult = DialogResult.Cancel;
                skip.DialogResult = DialogResult.Ignore;
                ask.CancelButton = later;
                ask.Controls.Add(update);
                ask.Controls.Add(later);
                ask.Controls.Add(skip);
                DialogResult answer = ask.ShowDialog(this);
                if (answer == DialogResult.Ignore)
                {
                    settings.SkippedVersion = release.Version;
                    Save();
                }
                if (answer != DialogResult.OK) return;
            }
            ApplyUpdate(release);
        }

        void ApplyUpdate(Updater.Release release)
        {
            Form waiting = new Form();
            waiting.Text = Text;
            waiting.FormBorderStyle = FormBorderStyle.FixedDialog;
            waiting.ControlBox = false;
            waiting.StartPosition = FormStartPosition.CenterParent;
            waiting.BackColor = Theme.Bg;
            waiting.ClientSize = new Size(380, 70);
            Label words = new Label();
            words.ForeColor = Theme.Fg;
            words.Font = Theme.Mono;
            words.SetBounds(16, 16, 350, 40);
            words.Text = "Downloading helper " + release.Version + "…";
            waiting.Controls.Add(words);
            string failure = null;
            Thread downloading = new Thread(delegate ()
            {
                try
                {
                    string path = Updater.Download(release, delegate (double done)
                    {
                        try { waiting.BeginInvoke((Action)delegate { words.Text = "Downloading helper " + release.Version + "… " + (int)(done * 100) + "%"; }); } catch { }
                    });
                    Updater.Swap(path);
                }
                catch (Exception error)
                {
                    failure = error.Message;
                }
                finally
                {
                    try { waiting.BeginInvoke((Action)delegate { waiting.Close(); }); } catch { }
                }
            });
            downloading.IsBackground = true;
            waiting.Shown += delegate { downloading.Start(); };
            waiting.ShowDialog(this);
            if (failure != null)
            {
                Updater.CleanUp();
                if (MessageBox.Show(this, "The update did not finish: " + failure +
                    "\n\nWindows Defender sometimes removes a new helper as it downloads. Open the releases page to get it by hand?",
                    Text, MessageBoxButtons.YesNo) == DialogResult.Yes)
                {
                    try { System.Diagnostics.Process.Start(string.IsNullOrEmpty(release.Page) ? Updater.Releases : release.Page); } catch { }
                }
                return;
            }
            try
            {
                List<string> args = new List<string>(Program.StartArgs);
                args.Remove("--updated");
                args.Add("--updated");
                System.Diagnostics.Process.Start(Application.ExecutablePath,
                    string.Join(" ", args.ConvertAll(a => a.Contains(" ") ? "\"" + a + "\"" : a).ToArray()));
            }
            catch (Exception error)
            {
                MessageBox.Show(this, "Helper " + release.Version + " is in place but did not start: " + error.Message + ". Start it again by hand.", Text);
            }
            Quit();
        }

        void EditPrinter(PrinterSettings chosen)
        {
            using (PrinterDialog dialog = new PrinterDialog(chosen))
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                int at = settings.Printers.IndexOf(chosen);
                settings.Printers.RemoveAll(delegate (PrinterSettings p) { return p.Id == dialog.Result.Id && p != chosen; });
                at = Math.Min(Math.Max(0, settings.Printers.IndexOf(chosen)), settings.Printers.Count);
                settings.Printers.Remove(chosen);
                settings.Printers.Insert(Math.Min(at, settings.Printers.Count), dialog.Result);
                Save();
                StartLinks();
                RebuildCards();
            }
        }

        void RemovePrinter(PrinterSettings chosen)
        {
            if (MessageBox.Show(this, "Stop watching " + chosen.Name + "?", Text, MessageBoxButtons.YesNo) != DialogResult.Yes) return;
            settings.Printers.Remove(chosen);
            Save();
            StartLinks();
            RebuildCards();
        }

        void SetStartWithWindows(bool on)
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKey, true))
                {
                    if (on) key.SetValue(RunName, "\"" + Application.ExecutablePath + "\" --tray");
                    else if (key.GetValue(RunName) != null) key.DeleteValue(RunName);
                }
                settings.StartWithWindows = on;
                Save();
            }
            catch (Exception e)
            {
                MessageBox.Show(this, "Could not change that: " + e.Message, Text);
            }
        }

        /** Puts the window back where it was last closed, when that is still on a screen. */
        void PlaceWindow()
        {
            int[] w = settings.Window;
            if (w == null || w.Length != 5) return;
            Rectangle place = new Rectangle(w[0], w[1], Math.Max(MinimumSize.Width, w[2]), Math.Max(MinimumSize.Height, w[3]));
            bool onScreen = false;
            foreach (Screen screen in Screen.AllScreens)
            {
                Rectangle seen = Rectangle.Intersect(screen.WorkingArea, place);
                if (seen.Width >= 200 && seen.Height >= 100) onScreen = true;
            }
            if (!onScreen) return;
            StartPosition = FormStartPosition.Manual;
            Bounds = place;
            if (w[4] == 1) Load += delegate { if (Visible && WindowState != FormWindowState.Minimized) WindowState = FormWindowState.Maximized; };
        }

        /** Remembers where the window is, for next time. */
        void RememberWindow()
        {
            if (!IsHandleCreated) return;
            Rectangle place = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
            if (place.Width < MinimumSize.Width || place.Height < MinimumSize.Height) return;
            int[] w = new int[] { place.X, place.Y, place.Width, place.Height, WindowState == FormWindowState.Maximized ? 1 : 0 };
            int[] old = settings.Window;
            if (old != null && old.Length == 5 && old[0] == w[0] && old[1] == w[1] && old[2] == w[2] && old[3] == w[3] && old[4] == w[4]) return;
            settings.Window = w;
            try { settings.Save(); } catch { }
        }

        void ShowWindow()
        {
            ShowInTaskbar = true;
            Show();
            WindowState = FormWindowState.Normal;
            Activate();
        }

        void Quit()
        {
            RememberWindow();
            quitting = true;
            tray.Visible = false;
            lock (linksGate)
            {
                foreach (PrinterLink l in links) l.Stop();
            }
            Application.Exit();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            // Closing the window keeps watching from the tray; Quit there stops it.
            if (Visible) RememberWindow();
            if (!quitting && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
                if (!toldAboutTray)
                {
                    toldAboutTray = true;
                    tray.ShowBalloonTip(4000, "Still watching your printers",
                        "The helper keeps running in the tray. Right-click its icon and choose Quit to stop it.", ToolTipIcon.Info);
                }
                return;
            }
            tray.Visible = false;
            base.OnFormClosing(e);
        }
    }

    static class Program
    {
        /** What the helper was started with, for starting the updated copy the same way. */
        public static string[] StartArgs = new string[0];

        [STAThread]
        static void Main(string[] args)
        {
            StartArgs = args;
            ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; // TLS 1.2
            BambuErrors.LoadSoon();
            bool first;
            string instance = "HueJobPrinterHelper.SingleInstance";
            if (Array.IndexOf(args, "--settings") >= 0) instance += "." + string.Join(" ", args).GetHashCode().ToString("x");
            using (Mutex single = new Mutex(true, instance, out first))
            {
                // An updated copy starts while the old one is closing: wait for it to let go.
                if (!first && Array.IndexOf(args, "--updated") >= 0)
                {
                    try { first = single.WaitOne(30000); }
                    catch (AbandonedMutexException) { first = true; }
                }
                if (!first)
                {
                    MessageBox.Show("The HueJob printer helper is already running. Look for its icon in the tray.", "HueJob printer helper");
                    return;
                }
                bool tray = Array.IndexOf(args, "--tray") >= 0;
                // Settings can be kept somewhere else: --settings "path\to\helper.json".
                int at = Array.IndexOf(args, "--settings");
                if (at >= 0 && at + 1 < args.Length) Settings.FilePath = Path.GetFullPath(args[at + 1]);
                Updater.CleanUp();
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new MainForm(tray));
            }
        }
    }
}
