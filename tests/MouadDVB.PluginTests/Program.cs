using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace MouadDVB.PluginTests
{
    public sealed class TestFailure : Exception { public TestFailure(string m) : base(m) { } }
    public sealed class TestSkipped : Exception { public TestSkipped(string m) : base(m) { } }

    public static class Assert
    {
        public static void True(bool cond, string what) { if (!cond) throw new TestFailure(what); }
        public static void Equal<T>(T expected, T actual, string what)
        {
            if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new TestFailure(what + ": expected " + expected + ", got " + actual);
        }
    }

    /// <summary>
    /// MouadDVB.PluginTests.exe [--plugin mdtest.dll] [--plugin64 mdtest64.dll] [--diag MdApiDiag.dll] [--report file]
    /// Exit code = number of failed tests. Runs as a 32-bit process, like the YOURINADVB engine.
    /// </summary>
    public static class Program
    {
        public static string Plugin32, Plugin64, Diag;
        private static readonly List<string> Lines = new List<string>();

        [STAThread]
        public static int Main(string[] args)
        {
            string report = "plugin-tests-report.txt";
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (args[i] == "--plugin") Plugin32 = args[i + 1];
                else if (args[i] == "--plugin64") Plugin64 = args[i + 1];
                else if (args[i] == "--diag") Diag = args[i + 1];
                else if (args[i] == "--report") report = args[i + 1];
            }
            string root = Path.Combine(AppContext.BaseDirectory, "TestData");
            MouadDVB.Plugins.AppPaths.SetRoots(AppContext.BaseDirectory.TrimEnd('\\', '/'), root);
            NOVA.Logging.Log.Init(root, "plugin-tests");
            MouadDVB.Plugins.Log.DebugEnabled = true;
            Out("YOURINADVB plugin host tests - " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " (" + (Environment.Is64BitProcess ? "64" : "32") + "-bit process)");
            Out("");

            var tests = new List<KeyValuePair<string, Action>>
            {
                new KeyValuePair<string, Action>("P1  Native MD-API plugin: load, AltDVB delivery (raw 184-byte chunks, capture thread), hang detection, filters, SET_PROGRAMM, DVB_COMMAND byte order", TestCases.Plugins),
                new KeyValuePair<string, Action>("P2  Diagnostic plugin MdApiDiag.dll: 9 checks, 3 load/run/shutdown cycles", TestCases.DiagPlugin),
                new KeyValuePair<string, Action>("P3  Engine pipeline: program from the interface, PMT with CA list to the plugin, program-only output, BISS key", TestCases.EnginePipeline),
                new KeyValuePair<string, Action>("P4  BISS: strict key parsing, verbatim keys, descrambling check (valid PES after descrambling; test descrambler, not CSA)", TestCases.BissChecks),
            };

            int pass = 0, fail = 0, skip = 0;
            foreach (var t in tests)
            {
                var sw = Stopwatch.StartNew();
                string outcome, detail = "";
                try { t.Value(); outcome = "PASS"; pass++; }
                catch (TestSkipped ex) { outcome = "SKIPPED"; detail = ex.Message; skip++; }
                catch (TestFailure ex) { outcome = "FAIL"; detail = ex.Message; fail++; }
                catch (Exception ex) { outcome = "FAIL"; detail = ex.GetType().Name + ": " + ex.Message + "\n" + ex.StackTrace; fail++; }
                Out(string.Format("[{0,-7}] {1}  ({2} ms){3}", outcome, t.Key, sw.ElapsedMilliseconds, detail.Length > 0 ? "\n          " + detail : ""));
            }
            Out("");
            Out("Result: " + pass + " passed, " + fail + " failed, " + skip + " skipped");
            try { File.WriteAllText(report, string.Join(Environment.NewLine, Lines), new UTF8Encoding(false)); } catch { }
            return fail;
        }

        public static void Out(string s)
        {
            Console.WriteLine(s);
            Lines.Add(s);
        }
    }
}
