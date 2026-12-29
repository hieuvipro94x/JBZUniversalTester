using JBZUniversalTester.Models;
using JBZUniversalTester.Services;
using JBZUniversalTester.Views;
using Microsoft.Data.Sqlite;

namespace JBZUniversalTester.SelfTests;

internal static partial class Program
{
    private static void TestOptionProfileIsolation()
    {
        string root = Path.Combine(Path.GetTempPath(), "JBZ-Options-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string path = Path.Combine(root, "QL PE.tht");
            ProductModel Part(string option) => new()
            {
                PartNumber = "COMMON", ProductName = "QL", HasMultipleParts = true,
                SourcePath = path, Option = option
            };
            var a = Part("A");
            var b = Part("B");
            var unknown = Part("C");
            Assert(PartSelectionWindow.ResolveSavedPart([a,b],b.SelectionKey) == b &&
                   PartSelectionWindow.ResolveSavedPart([a,b],a.LegacyPartKey) is null &&
                   PartSelectionWindow.ResolveSavedPart([a,b],unknown.SelectionKey) is null &&
                   PartSelectionWindow.ResolveSavedPart([a],a.LegacyPartKey) == a,
                "Require a unique Part match, preserving unambiguous legacy selection");
            var cfg = new ProductionSettings();
            ProductionConfigService.SetResistanceProfileForPath(cfg,path,
                [new() { Name = "R1", Enabled = true, Channel = 3, MinOhm = 10, MaxOhm = 20 }],a);
            ProductionConfigService.SetResistanceProfileForPath(cfg,path,[],b);
            ProductionConfigService.SetWaterProofProfileForPath(cfg,path,
                new WaterProofModelSettings { Enabled = true, PressMin = 42 },b);
            cfg.RelayWiringModesByModel[ProductionConfigService.ProfileKey(path,b)] = 1;
            string file = Path.Combine(root, "options.cfg");
            ProductionConfigService.SaveLegacyCfg(cfg,file);
            cfg = ProductionConfigService.LoadSavedSettings(file);
            foreach (ProductModel part in new[] { a, b })
            {
                cfg.ResistanceChannels = ProductionConfigService.GetResistanceProfileForPath(cfg,path,part);
                Assert(!ProductionConfigService.NeedsResistanceSetup(cfg,part) &&
                       cfg.ResistanceChannels[0].Enabled == (part == a) &&
                       ProductionConfigService.GetWaterProofProfileForPath(cfg,path,part).Enabled == (part == b) &&
                       ProductionConfigService.GetRelayWiringModeForPath(cfg,path,part) == (part == b ? 1 : 0),
                    "Saving one Part must not change any other Part on the same fixture");
                Assert(ProductionConfigService.NeedsResistanceSetup(cfg,unknown) &&
                       ProductionConfigService.GetResistanceProfileForPath(cfg,path,unknown).All(c => !c.Enabled),
                    "Unconfigured C never inherits the running channel and needs confirmation");
            }
            var other = Part("B");
            other.SourcePath = Path.Combine(root,"other","QL PE.tht");
            Assert(!ProductionConfigService.GetWaterProofProfileForPath(cfg,other.SourcePath,other).Enabled &&
                   ProductionConfigService.GetRelayWiringModeForPath(cfg,other.SourcePath,other) == 0,
                "Separate fixtures with the same filename must not share new overrides");
            cfg.RelayWiringModesByModel["QL PE"] = 1;
            Assert(ProductionConfigService.GetRelayWiringModeForPath(cfg,path,a) == 1,
                "Existing per-file configuration remains the fallback for old stations");
        }
        finally { Directory.Delete(root,true); }
    }

    private static void TestHistorySnapshotsAndExactFile()
    {
        string root = Path.Combine(Path.GetTempPath(), "JBZ-Audit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var db = Path.Combine(root,"history.db");
            var store = new TestHistoryStore(db);
            string file = Path.Combine(root,"A_1.tht");
            var at = DateTime.Now;
            ProductModel ModelAt(string path, string eco, string alc) => new()
            {
                SourcePath = path, PartNumber = "PN1", ProductName = "PART-" + eco,
                Eco = eco, Nco = "N" + eco, Alc = alc, VehicleType = "V" + eco
            };
            var first = ModelAt(file,"E1","LH");
            RenameTestRecord(store, first, 1, false, at);
            // Recreate the previous column set on this temporary fixture only.
            ExecuteSql(db, """
                DROP INDEX IX_Tests_ModelPathAtTest_HistoryAt;
                ALTER TABLE Tests DROP COLUMN PartNameAtTest;
                ALTER TABLE Tests DROP COLUMN EcoAtTest;
                ALTER TABLE Tests DROP COLUMN NcoAtTest;
                ALTER TABLE Tests DROP COLUMN AlcAtTest;
                ALTER TABLE Tests DROP COLUMN VehicleAtTest;
                ALTER TABLE Tests DROP COLUMN ModelPathAtTest;
                ALTER TABLE Tests DROP COLUMN ModelNameAtTest;
                UPDATE SchemaInfo SET SchemaVersion=10;
                """);
            store = new TestHistoryStore(db);
            Assert(File.Exists(db + $".pre-schema-v{TestHistoryStore.CurrentSchemaVersion}.backup") &&
                ScalarInt(db,"SELECT COUNT(*) FROM TestFaults;") == 1 &&
                ScalarInt(db,"SELECT COUNT(*) FROM WaterProofMeasurements;") == 1 &&
                ScalarInt(db,"SELECT COUNT(*) FROM ResistanceMeasurements;") == 1,
                "Pre-migration backup and all v10 child rows are preserved");
            int index = 1;
            foreach (string path in new[] { file, Path.Combine(root,"BA_1.tht"), Path.Combine(root,"AX1.tht"),
                         Path.Combine(root,"Other","A_1.tht") })
                RenameTestRecord(store, ModelAt(path,"E2","RH"), ++index, true, at);
            var criteria = new HistorySearchCriteria(null,null,null,"","ALL",MaxRows:1,ExactModelPath:file);
            var old = store.Search(criteria).Single();
            var next = store.Search(criteria with { BeforeHistoryAt = old.EffectiveTestStartedAt, BeforeId = old.Id }).Single();
            Assert(old.Eco == "E1" && old.Alc == "LH" && old.Nco == "NE1" && old.PartName == "PART-E1" &&
                   old.VehicleType == "VE1" && next.Eco == "E2" && next.Alc == "RH" && next.Id != old.Id &&
                   store.GetHistorySummary(criteria).Total == 2 && store.GetHistoryPartOptions().Count == 5,
                "Exact file filtering excludes suffixes, wildcards and same-name files in other folders");
            Assert(HistoryExportService.ExportCsv(Path.Combine(root,"export.csv"),store.EnumerateForExport(criteria)) == 2 &&
                   HistoryExportService.ExportXlsx(Path.Combine(root,"export.xlsx"),store.EnumerateForExport(criteria,true)) == 2 &&
                   ScalarText(db,"PRAGMA integrity_check;") == "ok" &&
                   ScalarInt(db,"SELECT COUNT(*) FROM pragma_foreign_key_check;") == 0,
                "Both exports include every filtered row and SQLite relationships stay valid");
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(root,true); }
    }
}
