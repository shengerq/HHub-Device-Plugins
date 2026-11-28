using Hhub.Core;
using Hhub.PluginUi;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Hhub.Mouse.Ui;

public sealed class MouseUiModule : IPluginUiModule
{
    public IPluginPageView CreatePage(PluginUiContext context, PluginPage page) => new MousePage(context);

    private sealed class MousePage : IPluginPageView
    {
        private readonly PluginUiContext _context;
        private readonly WebPluginPage _web;
        private readonly Grid _root = new();
        private readonly ToggleSwitch _lowBattery = new()
        {
            Header = "低电量灯光提示", OnContent = "开", OffContent = "关",
            Visibility = Visibility.Collapsed, IsEnabled = false, Margin = new Thickness(20, 0, 20, 14)
        };
        private bool _updating;
        private bool _sending;

        public MousePage(PluginUiContext context)
        {
            _context = context;
            _web = new(context, "web");
            _root.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
            _root.RowDefinitions.Add(new() { Height = GridLength.Auto });
            _root.Children.Add(_web.Root);
            Grid.SetRow(_lowBattery, 1);
            _root.Children.Add(_lowBattery);
            _web.SectionChanged += SectionChanged;
            _lowBattery.Toggled += Toggle;
        }

        public FrameworkElement Root => _root;
        public IReadOnlyList<FrameworkElement> HeaderControls => _web.HeaderControls;

        private void SectionChanged(string section)
        {
            _lowBattery.Visibility = section == "power" ? Visibility.Visible : Visibility.Collapsed;
            Refresh();
        }

        private async void Toggle(object sender, RoutedEventArgs args)
        {
            if (_updating || _sending || !_lowBattery.IsEnabled) return;
            var values = new Dictionary<string, JsonElement>
            {
                ["key"] = JsonSerializer.SerializeToElement("lowBatteryLed"),
                ["value"] = JsonSerializer.SerializeToElement(_lowBattery.IsOn)
            };
            if (_context.DeviceInstanceId is { } target)
                values["deviceInstanceId"] = JsonSerializer.SerializeToElement(target);
            _sending = true;
            _lowBattery.IsEnabled = false;
            try { await _context.RunAction(() => _context.Send("setSetting", values)); }
            finally { _sending = false; Refresh(); }
        }

        public void Refresh()
        {
            _web.Refresh();
            if (_sending || _lowBattery.Visibility != Visibility.Visible) return;
            var state = _context.Snapshot().GetValueOrDefault("state");
            bool current = _context.IsFresh() && _context.IsEnabled() && state.ValueKind == JsonValueKind.Object &&
                (_context.DeviceInstanceId is null || state.GetProperty("instanceIds").EnumerateArray().Any(id =>
                    string.Equals(id.GetString(), _context.DeviceInstanceId, StringComparison.OrdinalIgnoreCase)));
            var advanced = current ? state.GetProperty("advanced") : default;
            _updating = true;
            try
            {
                if (advanced.ValueKind == JsonValueKind.Object && advanced.TryGetProperty("lowBatteryLed", out var value)
                    && value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    _lowBattery.IsOn = value.GetBoolean();
                    _lowBattery.IsEnabled = true;
                }
                else _lowBattery.IsEnabled = false;
            }
            finally { _updating = false; }
        }

        public void Dispose()
        {
            _lowBattery.Toggled -= Toggle;
            _web.SectionChanged -= SectionChanged;
            _web.Dispose();
        }
    }
}
