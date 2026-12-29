using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using JBZUniversalTester.ModelEditor;
using JBZUniversalTester.ModelEditor.Pages;
using JBZUniversalTester.ModelEditor.Services;
using JBZUniversalTester.Services;
using JBZUniversalTester.Views;

namespace JBZUniversalTester.SelfTests;
internal static partial class Program
{
    private static void TestThtPartOptions()
    {
        const string text = "검사\t파트번호\tＥＣＯ\tＡＬＣ\t파트명\t옵 션\n" +
            "1\tOPTION-A\tCAR\tRH\tPART\tA\n1\tOPTION-B\tCAR\tRH\tPART\tB\n" +
            "1\tOPTION-C\tCAR\tLH\tPART\tC\n1\tNO-OPTION\tCAR\tRH\tPART\n\n" +
            "번 호\t커넥터\t핀 수\t외부 접속\t연결핀\t컨차수\t옵 션\n" +
            "\tCOMMON\t5\n\tCA\t1\t\t\t\tA\n\tCB\t1\t\t\t\tB\n\tCC\t1\t\t\t\tC\n\n" +
            "커넥터\t선이름\tＩ／Ｏ\t핀번호\t핀종류\t핀차수\t핀옵션\n" +
            "COMMON\tHP03\t1\t1\nCOMMON\tHP03\t2\t2\t\t\tA\nCOMMON\tHP03\t3\t3\t\t\t-A\n" +
            "COMMON\tONLY-A\t4\t4\nCOMMON\tONLY-A\t5\t5\n" +
            "CA\tHP03\t13\t1\nCB\tHP03\t25\t1\nCC\tHP03\t37\t1\n\n" +
            "선이름\t선연결\t굵 기\t색 깔\t선종류\t선차수\t선옵션\n" +
            "HP03\t\t0.5\tR\nONLY-A\t\t0.5\tB\t\t\tA";
        string root = Path.Combine(Path.GetTempPath(), "JBZ-ThtOptions-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string sample = Path.Combine(root, "Options.tht");
            var parser = new ThtModelParser();
            File.WriteAllBytes(sample, BuildMinimalThtFile(text));
            var models = parser.LoadAll(sample);
            var expected = new int[][] { [1, 2, 13], [1, 3, 25], [1, 3, 37], [1, 3] };
            Assert(models.Select(model => model.Option).SequenceEqual(["A", "B", "C", ""]),
                "The selected Part retains its native Option");
            for (int i = 0; i < models.Count; i++)
            {
                Assert(models[i].Nets.Single(net => net.Name == "HP03").IoNumbers.SequenceEqual(expected[i]),
                    "Connector and signed PIN options select the right HP03 endpoints");
                Assert(models[i].Nets.Any(net => net.Name == "ONLY-A") == (i == 0),
                    "An inactive wire does not create a continuity requirement");
            }

            string native = Path.Combine(root, "Editor.tht");
            File.Copy(Path.Combine(Environment.CurrentDirectory, "Tests", "Fixtures", "MultiPartOptions.tht"), native);
            var editor = ThtFileService.Load(native);
            var tracker = new DocumentChangeTracker();
            tracker.MarkSaved(editor);
            OnSettingsDispatcher(async () =>
            {
                var connectorPage = new ConnectorPage();
                connectorPage.LoadData(editor);
                var optionConnector = connectorPage.Rows.First(row => row.Option.Length > 0);
                optionConnector.Option = "A B";
                editor.Connectors = connectorPage.ReadData();

                var pinPage = new PinPage();
                pinPage.LoadData(editor.Pins, editor.ThtState!.PinRows);
                var optionPin = pinPage.Rows.First(row => row.PinOption.Length > 0);
                int io = optionPin.Io;
                optionPin.PinOption = "-C";
                editor.Pins = pinPage.ReadData();

                var linePage = new LinePage();
                linePage.LoadData(editor.Pins);
                var wireRow = linePage.Rows.First(row => row.Line.Length > 0);
                string wire = wireRow.Line;
                wireRow.WireOption = "B C";
                var grid = (DataGrid)linePage.FindName("Grid");
                typeof(LinePage).GetMethod("Grid_CellEditEnding", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(linePage, [grid, new DataGridCellEditEndingEventArgs(grid.Columns[^1],
                        new DataGridRow { Item = wireRow }, new TextBox(), DataGridEditAction.Commit)]);
                editor.Pins = linePage.ReadData();
                editor.Base.EoNo = "B C";
                Assert(tracker.HasChanges(editor), "Option-only edits mark the document dirty");
                IntegratedThtStore.Save(editor, native, IntegratedThtStore.Fingerprint(native));

                var saved = ThtFileService.Load(native);
                Assert(saved.Base.EoNo == "B C" && saved.Connectors.Single(c => c.Name == optionConnector.Name).Option == "A B" &&
                    saved.Pins.Single(p => p.Io == io).PinOption == "-C" && saved.Pins.First(p => p.Line == wire).WireOption == "B C",
                    "Part, connector, PIN and wire options save in the original native columns");
                await Task.CompletedTask;
            });
        }
        finally { Directory.Delete(root, true); }
    }

    private static void SetEditorPartPicker(ThtEditorPage page, Func<PartSelectionWindow, bool?> choose) =>
        typeof(ThtEditorPage).GetProperty("ShowPartDialog", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(page, choose);

    private static void TestMultiPartThtEditor()
    {
        TestMultiPartThtEditorFile(Path.Combine(Environment.CurrentDirectory,"Tests","Fixtures","MultiPartOptions.tht"));
    }
    private static void TestMultiPartThtEditorFile(string source)
    {
        string root=Path.Combine(Path.GetTempPath(),"JBZ-MultiPartEditor-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        byte[] original=File.ReadAllBytes(source);
        try
        {
            string path=Path.Combine(root,"MULTIPART.tht"); File.WriteAllBytes(path,original);
            var doc=ThtFileService.Load(path);
            var originalRows=doc.ThtState!.ProductRows.Select(r=>r.ToArray()).ToArray();
            Assert(originalRows.Length==3 && originalRows.Select(r=>r[5]).SequenceEqual(new[]{"C","A","B"}),"Real native fixture has three option-scoped parts");
            string pinRows=System.Text.Json.JsonSerializer.Serialize(doc.ThtState.PinRows);
            string connectorRows=System.Text.Json.JsonSerializer.Serialize(doc.ThtState.ConnectorRows);
            var productionParts = new ThtModelParser().LoadAll(path);
            var tracker=new DocumentChangeTracker(); tracker.MarkSaved(doc);
            for(int i=0;i<3;i++) { ThtFileService.SelectPart(doc,i); Assert(doc.Base.Number==originalRows[i][1] && !tracker.HasChanges(doc),"Selecting a part neither mutates metadata nor marks the document dirty"); }
            var invalid=doc.Clone(); invalid.Base.Name="INVALID\tNAME";
            ThtFileService.SelectPart(invalid,0);
            bool refused=false;
            try { IntegratedThtStore.Save(invalid,path,IntegratedThtStore.Fingerprint(path)); }
            catch (JBZUniversalTester.ModelEditor.Models.ValidationException) { refused=true; }
            Assert(refused && File.ReadAllBytes(path).SequenceEqual(original),"Invalid hidden part cells are rejected before replacing the source");
            IntegratedThtStore.Save(doc.Clone(),path,IntegratedThtStore.Fingerprint(path));
            Assert(File.ReadAllBytes(path).SequenceEqual(original),"Untouched multi-part save preserves exact original bytes");
            OnSettingsDispatcher(async ()=>
            {
                var page=new ThtEditorPage();
                int prompts = 0;
                int? choice = 2;
                int previousSelection = -1;
                int rowCount = 0;
                SetEditorPartPicker(page, dialog =>
                {
                    prompts++;
                    var list = (ListBox)dialog.FindName("PartList");
                    rowCount = list.Items.Count;
                    previousSelection = list.SelectedIndex;
                    dialog.WindowStartupLocation = WindowStartupLocation.Manual;
                    dialog.Left = dialog.Top = -10000;
                    dialog.Loaded += (_, _) =>
                    {
                        if (choice is not int selected) { dialog.DialogResult = false; return; }
                        list.SelectedIndex = selected;
                        typeof(PartSelectionWindow).GetMethod("Accept", BindingFlags.Instance | BindingFlags.NonPublic)!
                            .Invoke(dialog, null);
                    };
                    return dialog.ShowDialog();
                });
                await page.OpenPathAsync(path, productionParts[1].SelectionKey);
                var combo=(ComboBox)page.FindName("PartCombo");
                Assert(combo.Items.Cast<object>().Select(item => item.ToString()).SequenceEqual(originalRows.Select(row => row[1])) &&
                       combo.SelectedItem.ToString() == originalRows[2][1] && combo.Height >= 38,
                    "The quick selector displays just the part number and has a large click target");
                Assert(prompts == 1 && rowCount == 3 && previousSelection == 1 && combo.SelectedIndex == 2 &&
                    combo.Items.Count == 3 && !page.HasUnsavedChanges,
                    "The shared picker highlights A but opens the explicitly selected B without edits");
                var initialBase = (BasePage)((ContentControl)page.FindName("ContentHost")).Content;
                Assert(initialBase.ReadData().Number == originalRows[2][1] && initialBase.ReadData().EoNo == "B",
                    "The editor opens the selected row and its exact Option");
                ((TextBox)initialBase.FindName("NameBox")).Text = "UNSAVED B";
                choice = null;
                await page.OpenPathAsync(path);
                Assert(prompts == 2 && previousSelection == -1 && combo.SelectedIndex == 2 &&
                       page.HasUnsavedChanges && initialBase.ReadData().Name == "UNSAVED B" &&
                       File.ReadAllBytes(path).SequenceEqual(original),
                    "Cancel keeps pending edits and does not open the first row or write to disk");
                choice = 1;
                ((Button)page.FindName("ChoosePartButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert(prompts == 3 && previousSelection == 2 && combo.SelectedIndex == 1 && initialBase.ReadData().EoNo == "A",
                    "The editor can reopen the same picker to switch Part");
                for(int i=0;i<3;i++)
                {
                    combo.SelectedIndex=i;
                    var basic=(FrameworkElement)((ContentControl)page.FindName("ContentHost")).Content;
                    Assert(((TextBox)basic.FindName("NumberBox")).Text==originalRows[i][1],"Part selection loads the correct metadata");
                    ((TextBox)basic.FindName("NameBox")).Text="EDITED PART "+i;
                }
                var wireNav = (System.Windows.Controls.Primitives.ToggleButton)page.FindName("LineNav");
                typeof(ThtEditorPage).GetMethod("Nav_Click", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(page, [wireNav, new RoutedEventArgs()]);
                page.Measure(new Size(1366, 768));
                page.Arrange(new Rect(0, 0, 1366, 768));
                page.UpdateLayout();
                var lines = (LinePage)((ContentControl)page.FindName("ContentHost")).Content;
                var grid = (DataGrid)lines.FindName("Grid");
                combo.SelectedIndex = 1;
                combo.SelectedIndex = 0;
                combo.SelectedIndex = 2;
                foreach (int i in new[] { 2, 1, 0, 2 })
                {
                    combo.SelectedIndex = i;
                    await lines.PreviewReady;
                    var expected = productionParts[i].Nets.SelectMany(net => net.IoNumbers).Distinct().Order();
                    var visible = grid.Items.OfType<LineRow>().ToArray();
                    string label = ((TextBlock)lines.FindName("PartOptionText")).Text;
                    Assert(label.EndsWith(originalRows[i][5]) &&
                        visible.Select(row => row.Io).Distinct().Order().SequenceEqual(expected) &&
                        visible.All(row => row.ConnectedIos.Length > 0),
                        $"The wire tab follows the selected Part {i}: {label}; visible [{string.Join(',', visible.Select(row => row.Io))}]; expected [{string.Join(',', expected)}]");
                }
                var bWire = grid.Items.OfType<LineRow>().Single(row => row.Io == 25);
                Assert(bWire.ConnectedIos == "1" && bWire.WireOptionDisplay == "B" && bWire.WireOption == "",
                    "An option inherited from the Part is visible without replacing the native wire option");
                var search = (TextBox)lines.FindName("WireSearchBox");
                var searchStatus = (TextBlock)lines.FindName("WireSearchStatus");
                var find = typeof(LinePage).GetMethod("FindWire_Click", BindingFlags.Instance | BindingFlags.NonPublic)!;
                search.Text = "IO13";
                find.Invoke(lines, [lines, new RoutedEventArgs()]);
                Assert(searchStatus.Text == "Không tìm thấy", "Part B search does not select hidden Part A rows");
                var showAll = (CheckBox)lines.FindName("ShowAllPins");
                showAll.IsChecked = true;
                Assert(grid.Items.Count == doc.Pins.Count, "Show all permits editing rows from other Parts");
                find.Invoke(lines, [lines, new RoutedEventArgs()]);
                Assert(grid.CurrentCell.Item is LineRow { Io: 13 }, "Show all makes hidden IO searchable again");
                showAll.IsChecked = false;
                Assert(grid.Items.Count < doc.Pins.Count, "Returning to the selected Part hides inactive rows again");
                Assert(await page.SaveAsync() && combo.SelectedIndex==2 && !page.HasUnsavedChanges,"UI saves all pending part edits and retains selected part");
                byte[] saved=File.ReadAllBytes(path);
                combo.SelectedIndex=0;combo.SelectedIndex=1;
                Assert(!page.HasUnsavedChanges && await page.SaveAsync() && File.ReadAllBytes(path).SequenceEqual(saved),"Switching parts after saving does not trigger another write");
                typeof(ThtEditorPage).GetMethod("ShowPage", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, [0]);
                ((TextBox)initialBase.FindName("NumberBox")).Text = originalRows[2][1];
                combo.SelectedIndex = 2;
                Assert(combo.SelectedItem.ToString() == originalRows[2][1] && initialBase.ReadData().EoNo == "B",
                    "A repeated number still selects the correct B row");
                combo.SelectedIndex = 1;
                Assert(combo.SelectedItem.ToString() == originalRows[2][1] && initialBase.ReadData().EoNo == "A" &&
                       File.ReadAllBytes(path).SequenceEqual(saved), "The matching A row remains independently selectable without saving");
            });
            var savedDoc=ThtFileService.Load(path);
            for(int i=0;i<3;i++)
            {
                var expected=originalRows[i].ToArray(); expected[4]="EDITED PART "+i;
                Assert(savedDoc.ThtState!.ProductRows[i].SequenceEqual(expected),"All hidden part cells and option markers survive editing another part");
            }
            Assert(System.Text.Json.JsonSerializer.Serialize(savedDoc.ThtState!.PinRows)==pinRows &&
                System.Text.Json.JsonSerializer.Serialize(savedDoc.ThtState.ConnectorRows)==connectorRows,"Native connector/pin option masks remain unchanged");
            ThtFileService.SelectPart(savedDoc,1); savedDoc.Pins.First(p=>p.Color.Length>0).Color="G";
            IntegratedThtStore.Save(savedDoc,path,IntegratedThtStore.Fingerprint(path));
            var models=new ThtModelParser().LoadAll(path);
            Assert(models.Count==3 && models.Select(m=>m.PartNumber).SequenceEqual(originalRows.Select(r=>r[1])) &&
                models.Select(m=>m.ProductName).SequenceEqual(new[]{"EDITED PART 0","EDITED PART 1","EDITED PART 2"}),"Runtime parser still reads all parts after shared wiring edits");
            Assert(File.ReadAllBytes(source).SequenceEqual(original),"User source is never modified during regression tests");
        }
        finally { Directory.Delete(root,true); }
    }
}
