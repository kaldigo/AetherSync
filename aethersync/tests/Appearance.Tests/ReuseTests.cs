using System.Security.Cryptography;
using AetherSync.PlayerData.Pairs;

internal static class ReuseTests
{
    private static void Check(bool ok,string label)
    {
        if (!ok) throw new InvalidOperationException(label);
    }

    internal static void Run()
    {
        var folder = Directory.CreateTempSubdirectory("appearance-reuse-");
        try
        {
            string dir = folder.FullName;
            const string path = "chara/equipment/e0010/model/c0201e0010_glv.mdl";
            var slot = RefitIndex.Slot(path);
            var model = Path.Combine(dir,"local.mdl");
            var indexFile = Path.Combine(dir,"test-index.json");
            File.WriteAllText(model,"glove-a");
            File.WriteAllText(Path.Combine(dir,"ignored.json"),"private");
            Check(RefitIndex.IsClothing(path) && !RefitIndex.IsClothing("chara/human/face.mdl"),"clothing scope");
            Check(LocalAppearanceCatalog.Supports("shader/sm5/shpk/skin.shpk")
                && !LocalAppearanceCatalog.Supports("shader/sm5/shpk/characterlegacy.shpk")
                && !LocalAppearanceCatalog.Supports("chara/test.pap"),"path allowlist");

            // The production hash service supplies SHA1 and BLAKE3. Use a
            // deterministic second key to isolate index and selection behaviour.
            string sha1 = Convert.ToHexString(SHA1.HashData(File.ReadAllBytes(model)));
            string alternate = new('A',64);
            var index = new RefitIndex(indexFile);
            index.Load();
            var row = new RefitIndex.Row(slot,sha1,alternate,sha1);
            index.Add(row);
            index.Flush();
            Check(!File.ReadAllText(indexFile).Contains(path),"raw game path persisted");
            var reopened = new RefitIndex(indexFile);
            reopened.Load();
            Check(reopened.Find(slot,alternate.ToLowerInvariant()) == row,"restart / algorithm change");
            Check(reopened.LeaseKeys(alternate).ToHashSet().SetEquals([sha1,alternate]),"lease both identities");
            Check(reopened.Find(slot,new string('B',64)) == null && reopened.Find(RefitIndex.Slot("other"),sha1) == null,
                "exact output and slot required");
            reopened.Forget(row);
            reopened.Flush();
            var evicted = new RefitIndex(indexFile);
            evicted.Load();
            Check(evicted.Find(slot,alternate)==null,"eviction survived restart");
            File.WriteAllText(indexFile,"{truncated");
            new RefitIndex(indexFile).Load();
            index.Add(row with { Storage = "../not-a-hash" });
            Check(index.Find(slot,sha1)==row,"invalid metadata");
            int reads=0;
            var catalog = new LocalAppearanceCatalog((file,token) =>
            {
                reads++;
                Check(file==model,"unexpected inventory file");
                return (sha1,alternate);
            },(file,hash,token)=>Convert.ToHexString(SHA1.HashData(File.ReadAllBytes(file)))==sha1);
            catalog.Refresh([dir],[".mdl"],default);
            Check(catalog.Resolve(sha1,".mdl",default)==model && catalog.Resolve(alternate,".mdl",default)==model,
                "both wire keys");
            Check(catalog.Resolve(sha1,".tex",default)==null,"wrong type");
            catalog.Refresh([dir],[".mdl"],default);
            Check(reads==1,"inventory reuse");
            File.WriteAllText(model,"glove-b");
            Check(catalog.Resolve(sha1,".mdl",default)==null,"changed bytes");
            File.Delete(model);
            Check(catalog.Resolve(alternate,".mdl",default)==null,"deleted file");
            catalog.Refresh([],[".mdl"],default);
            Check(catalog.Resolve(sha1,".mdl",default)==null,"provider gone");
            Console.WriteLine("Local catalog and persistent clothing index tests passed.");
        }
        finally { folder.Delete(true); }
    }
}
