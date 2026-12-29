using System.Windows;
using System.Windows.Input;
using JBZUniversalTester.Models;

namespace JBZUniversalTester.Views;

public partial class PartSelectionWindow : Window
{
    private readonly IReadOnlyList<ProductModel> _models;

    public ProductModel? SelectedModel { get; private set; }

    public PartSelectionWindow(IReadOnlyList<ProductModel> models, string preferredPartKey)
    {
        InitializeComponent();
        DialogViewport.Attach(this);
        _models = models;
        PartList.ItemsSource = models.Select(model => new PartChoice(
            model.PartNumber,
            $"{model.ProductName}  ECO:{model.Eco}  NCO:{model.Nco}  ALC:{model.Alc}  Option: {(model.Option.Length == 0 ? "—" : model.Option)}",
            model)).ToArray();
        var match = ResolveSavedPart(models, preferredPartKey);
        PartList.SelectedIndex = match is null ? -1 : models.ToList().IndexOf(match);
    }

    public static ProductModel? ResolveSavedPart(IReadOnlyList<ProductModel> models, string key)
    {
        if (models.Count == 1 && string.IsNullOrWhiteSpace(key)) return models[0];
        var matches = models.Where(model =>
            model.SelectionKey.Equals(key, StringComparison.OrdinalIgnoreCase) ||
            model.LegacyPartKey.Equals(key, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    private void Select_Click(object sender, RoutedEventArgs e) => Accept();
    private void PartList_MouseDoubleClick(object sender, MouseButtonEventArgs e) => Accept();

    private void Accept()
    {
        if (PartList.SelectedItem is not PartChoice choice)
            return;
        SelectedModel = choice.Model;
        DialogResult = true;
    }

    public static string PartKey(ProductModel model) =>
        model.SelectionKey;

    private sealed record PartChoice(string PartNumber, string Description, ProductModel Model);
}
