using System.Windows;
using System.Windows.Controls;
using JGF.Application.Services;
using JGF.Domain.Entities;

namespace JGF.Desktop.Views.Controls;

public partial class NumberSeriesMasterControl : UserControl
{
    private readonly INumberSeriesService _seriesService;

    public NumberSeriesMasterControl(INumberSeriesService seriesService)
    {
        InitializeComponent();
        _seriesService = seriesService;
        Loaded += async (s, e) => await LoadAsync();
    }

    private async Task LoadAsync()
    {
        var list = await _seriesService.GetAllSeriesAsync();
        GridSeries.ItemsSource = list
            .Where(s => s.IsActive)
            .OrderBy(s => s.SeriesType)
            .ThenBy(s => s.Prefix)
            .ToList();
    }

    private async void OnSaveClick(object sender, RoutedEventArgs e)
    {
        if (GridSeries.ItemsSource is IEnumerable<NumberSeries> seriesList)
        {
            try
            {
                foreach (var s in seriesList)
                {
                    if (string.IsNullOrWhiteSpace(s.Prefix) || string.IsNullOrWhiteSpace(s.FinancialYear)) continue;
                    await _seriesService.CreateOrUpdateSeriesAsync(s);
                }
                MessageBox.Show("Number series updated successfully!", "Success", MessageBoxButton.OK, MessageBoxImage.Information);
                await LoadAsync();
            }
            catch (Exception ex)
            {
                var detail = ex.InnerException?.Message ?? ex.Message;
                MessageBox.Show($"Could not save number series:\n\n{detail}", "Save Error", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }
}

