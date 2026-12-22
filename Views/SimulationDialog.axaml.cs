using System.Globalization;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using QuakeO.Configuration;
using QuakeO.Models;

namespace QuakeO.Views;

public partial class SimulationDialog : Window
{
    private const double MaximumElapsedSeconds = 31_536_000;

    private readonly TextBox _titleInput;
    private readonly TextBox _magnitudeInput;
    private readonly TextBox _depthInput;
    private readonly TextBox _latitudeInput;
    private readonly TextBox _longitudeInput;
    private readonly TextBox _elapsedSecondsInput;
    private readonly TextBox _serialInput;
    private readonly CheckBox _isWarningInput;
    private readonly CheckBox _isFinalInput;
    private readonly TextBlock _validationText;

    public Earthquake? CreatedEarthquake { get; private set; }
    internal TimeProvider EventClock { get; init; } = TimeProvider.System;
    public event EventHandler? MapPickRequested;

    public SimulationDialog() : this(AppSettings.Load(AppContext.BaseDirectory))
    {
    }

    public SimulationDialog(AppSettings settings)
    {
        AvaloniaXamlLoader.Load(this);
        _titleInput = this.FindControl<TextBox>("TitleInput")!;
        _magnitudeInput = this.FindControl<TextBox>("MagnitudeInput")!;
        _depthInput = this.FindControl<TextBox>("DepthInput")!;
        _latitudeInput = this.FindControl<TextBox>("LatitudeInput")!;
        _longitudeInput = this.FindControl<TextBox>("LongitudeInput")!;
        _elapsedSecondsInput = this.FindControl<TextBox>("ElapsedSecondsInput")!;
        _serialInput = this.FindControl<TextBox>("SerialInput")!;
        _isWarningInput = this.FindControl<CheckBox>("IsWarningInput")!;
        _isFinalInput = this.FindControl<CheckBox>("IsFinalInput")!;
        _validationText = this.FindControl<TextBlock>("ValidationText")!;

        _titleInput.Text = settings.SimulationTitle;
        _magnitudeInput.Text = Format(settings.SimulationMagnitude);
        _depthInput.Text = Format(settings.SimulationDepthKm);
        _latitudeInput.Text = Format(settings.SimulationLatitude);
        _longitudeInput.Text = Format(settings.SimulationLongitude);
        _elapsedSecondsInput.Text = Format(settings.SimulationElapsedSeconds);
        _serialInput.Text = settings.SimulationSerial?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        _isWarningInput.IsChecked = settings.SimulationIsWarning;
        _isFinalInput.IsChecked = settings.SimulationIsFinal;
    }

    private void OnGenerateClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var title = _titleInput.Text?.Trim();
        if (string.IsNullOrWhiteSpace(title))
        {
            ShowValidation(Strings.EmptyEventName, _titleInput);
            return;
        }

        if (!TryReadNumber(_magnitudeInput, Strings.Magnitude, 0, 10, out var magnitude) ||
            !TryReadNumber(_depthInput, Strings.Depth, 0, 700, out var depth) ||
            !TryReadNumber(_latitudeInput, Strings.Latitude, -90, 90, out var latitude) ||
            !TryReadNumber(_longitudeInput, Strings.Longitude, -180, 180, out var longitude) ||
            !TryReadNumber(
                _elapsedSecondsInput,
                Strings.Elapsed,
                0,
                MaximumElapsedSeconds,
                out var elapsedSeconds))
        {
            return;
        }

        if (!TryReadSerial(out var serial))
        {
            return;
        }

        var isWarning = _isWarningInput.IsChecked == true;
        var isFinal = _isFinalInput.IsChecked == true;
        CreatedEarthquake = new Earthquake(
            title,
            magnitude,
            depth,
            latitude,
            longitude,
            EventClock.GetUtcNow().AddSeconds(-elapsedSeconds),
            isFinal ? Strings.SimulationFinal : isWarning ? Strings.SimulationAlert : Strings.SimulationForecast,
            IsWarning: isWarning,
            IsFinal: isFinal,
            Serial: serial,
            Source: EarthquakeSource.Simulation);
        Close();
    }

    private void OnCancelClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => Close();

    private void OnPickMapLocationClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => MapPickRequested?.Invoke(this, EventArgs.Empty);

    public void SetPickedCoordinates(double latitude, double longitude)
    {
        _latitudeInput.Text = latitude.ToString("F5", CultureInfo.InvariantCulture);
        _longitudeInput.Text = longitude.ToString("F5", CultureInfo.InvariantCulture);
        _validationText.Text = string.Format(Strings.SelectedEpicenter, _latitudeInput.Text, _longitudeInput.Text);
    }

    private bool TryReadNumber(TextBox input, string name, double minimum, double maximum, out double value)
    {
        if (double.TryParse(input.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
            double.IsFinite(value) &&
            value >= minimum &&
            value <= maximum)
        {
            return true;
        }

        ShowValidation(string.Format(Strings.InvalidNumber, name, minimum, maximum), input);
        return false;
    }

    private bool TryReadSerial(out int? serial)
    {
        var text = _serialInput.Text?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            serial = null;
            return true;
        }

        if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) &&
            value > 0)
        {
            serial = value;
            return true;
        }

        serial = null;
        ShowValidation(Strings.InvalidSerial, _serialInput);
        return false;
    }

    private void ShowValidation(string message, TextBox input)
    {
        _validationText.Text = message;
        input.Focus();
    }

    private static string Format(double value)
        => value.ToString("0.####", CultureInfo.InvariantCulture);
}
