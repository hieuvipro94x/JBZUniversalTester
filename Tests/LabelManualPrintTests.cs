using System.Reflection;
using JBZUniversalTester.Models;
using JBZUniversalTester.Views;

namespace JBZUniversalTester.SelfTests;

internal static partial class Program
{
    private static void TestManualLabelSettingsIsolation()
    {
        OnSettingsDispatcher(async () =>
        {
            ProductionSettings? saved = null;
            var vm = new JBZUniversalTester.ViewModels.ProductionSettingsViewModel(
                initialSettings: new ProductionSettings { MasterFaultRequiredCount = 0 },
                saveSettings: snapshot => saved = snapshot);
            var page = new ProductionSettingsPage(null, vm);
            try
            {
                string configBefore = System.Text.Json.JsonSerializer.Serialize(vm.Settings);
                var picker = (System.Windows.Controls.ComboBox)page.FindName("LabelTemplateTypeComboBox");
                picker.SelectedValue = LabelSettings.BcwTemplate;
                vm.ManualLabel.PrinterCom = "COM999";
                vm.ManualLabel.BcwVehicleCode = "ZZ";
                JBZUniversalTester.Services.BuiltInLabelTemplateStore.SaveOverride(vm.ManualLabel, LabelSettings.BcwTemplate, JBZUniversalTester.Services.BuiltInLabelTemplateStore.Load(JBZUniversalTester.Services.BuiltInLabelTemplateStore.ReferenceFor(LabelSettings.BcwTemplate)));
                Assert(vm.ManualLabel.TemplateType == LabelSettings.BcwTemplate &&
                       System.Text.Json.JsonSerializer.Serialize(vm.Settings) == configBefore,
                    "Manual template/transport/BCW/override edits leave configuration unchanged");
                int closed = 0;
                page.RequestClose += (_, _) => closed++;
                await page.TryLeaveAsync();
                Assert(closed == 1 && saved is null, "Back from manual printing closes without confirmation or saving");
                vm.Settings.DeviceName = "OTHER-CONFIG-EDIT";
                await vm.SaveAsync();
                Assert(saved is not null && saved.Label.PrinterCom != "COM999" &&
                       saved.Label.BcwVehicleCode != "ZZ" && saved.Label.TemplateType != LabelSettings.BcwTemplate,
                    "Saving another configuration group never persists the manual print session");
            }
            finally { page.ReleasePageResources(); }
        });
    }

    private static void TestSmallQrManualPrintStart()
    {
        var minimum = typeof(ProductionSettingsPage).GetMethod("MinimumBatchPrintLot",
            BindingFlags.Static | BindingFlags.NonPublic)!;
        Assert((long)minimum.Invoke(null, new object[] { LabelSettings.SmallQrTemplate })! == 1,
            "Small QR batches reject LOT zero and begin at one");
        Assert((long)minimum.Invoke(null, new object[] { LabelSettings.SmallTemplate })! == 0,
            "Other label types retain their original valid LOT range");
        var validRange = typeof(ProductionSettingsPage).GetMethod("IsValidBatchPrintRange",
            BindingFlags.Static | BindingFlags.NonPublic)!;
        bool Valid(long first, long last) => (bool)validRange.Invoke(null,
            new object[] { first, last, LabelSettings.SmallQrTemplate })!;
        Assert(!Valid(1, 2001) && !Valid(999, 2999) && Valid(2001, 2999) && Valid(999, 1999) && !Valid(2000, 2000) && !Valid(1999, 2001),
            "Reject a batch containing two LOTs that map to the same printed QR before sending any job");
        Assert(Valid(1, 120), "A batch of 120 labels must be accepted");
        Assert(!Valid(0, 120) && !Valid(120, 1), "QR ranges reject zero and reversed endpoints");
        var model = new ProductModel { PartNumber = "PRINT-ONLY-PART", ProductName = "PRINT PRODUCT" };
        var settings = new LabelSettings { TemplateType = LabelSettings.SmallQrTemplate };
        for (long lot = 1; lot <= 120; lot++)
        {
            var request = LabelPrintRequest.Capture(new TestHistoryRecord
            {
                Finished = new DateTime(2026, 10, 8, 10, 0, 0), LotNo = lot,
                CycleId = "BATCH-PRINT-" + lot, PartNumber = model.PartNumber
            }, model, settings);
            Assert(request.Data.LotNo == lot && request.Data.Barcode.EndsWith(lot.ToString("D4"), StringComparison.Ordinal),
                "Manual QR LOT 1 through 120 produces every label from 0001 through 0120");
            Assert(request.Data.PartNumber == "PRINT-ONLY-PART",
                "The print request uses the chosen print model identity");
        }
    }
}
