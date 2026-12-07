using System;
using System.Collections.Generic;
using System.IO;

namespace TS3CoOp.Packer
{
    /// <summary>
    /// Packs TS3CoOp.dll and its tuning XML into TS3CoOp.package, and optionally copies it to Mods.
    /// Normally run by the build (see TS3CoOp.Packer.targets), not by hand.
    /// </summary>
    internal class Program
    {
        // Returns 0 on success and 1 on failure, so a failed pack also fails the build.
        static int Main(string[] args)
        {
            try
            {
                var opt = new Dictionary<string, string>();
                for (int i = 0; i < args.Length; i++)
                {
                    if (!args[i].StartsWith("--") || i + 1 >= args.Length) return Usage();
                    opt[args[i]] = args[++i];
                }
                if (!opt.ContainsKey("--dll") || !opt.ContainsKey("--tuning") || !opt.ContainsKey("--out")) return Usage();

                string dllPath = opt["--dll"], xmlPath = opt["--tuning"], outPath = opt["--out"];
                if (!File.Exists(dllPath)) return Fail("DLL not found: " + dllPath);
                if (!File.Exists(xmlPath)) return Fail("Tuning XML not found: " + xmlPath);

                // The game finds both resources by the FNV64 hash of their names, so the names
                // must match the assembly name and the tuning class (TS3CoOp.Instantiator).
                DbpfWriter.Write(outPath, new List<DbpfResource> {
                    new DbpfResource(0x073FAA07, 0, Fnv.Hash64("TS3CoOp"), ScriptResource.Build(File.ReadAllBytes(dllPath))),  // S3SA
                    new DbpfResource(0x0333406C, 0, Fnv.Hash64("TS3CoOp.Instantiator"), File.ReadAllBytes(xmlPath)) });      // _XML
                Console.WriteLine("TS3CoOp.Packer: wrote " + Path.GetFullPath(outPath));

                if (opt.ContainsKey("--copy-to"))
                {
                    string dest = Path.Combine(opt["--copy-to"], Path.GetFileName(outPath));
                    // The game locks its packages while it's running, so this is the copy most likely to fail.
                    try { File.Copy(outPath, dest, true); }
                    catch (IOException e) { return Fail("could not copy to " + dest + " (is the game running?) " + e.Message); }
                    Console.WriteLine("TS3CoOp.Packer: copied to " + dest);
                }
                return 0;
            }
            catch (Exception e) { return Fail(e.Message); }
        }

        static int Usage()
        {
            Console.WriteLine("Usage: TS3CoOp.Packer --dll <dll> --tuning <xml> --out <package> [--copy-to <Mods\\Packages>]");
            return 1;
        }

        // The "TS3CoOp.Packer : error :" prefix is the format VS recognises, so the message
        // shows up in the Error List instead of being buried in the build output.
        static int Fail(string msg) { Console.Error.WriteLine("TS3CoOp.Packer : error : " + msg); return 1; }
    }
}