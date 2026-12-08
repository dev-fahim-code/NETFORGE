using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;

namespace NETFORGE;

public partial class App : Application
{
    // Themed dropdown (ComboBox) look. Loaded at startup and TESTED there (WPF builds templates lazily, so a
    // mistake would otherwise only show up on screen). If anything fails, NETFORGE falls back to plain,
    // readable light dropdowns instead of broken ones. The colours are {DynamicResource ...} names from
    // AppTheme.cs, so the dropdowns switch between dark and light together with the rest of the app.
    private const string DropdownThemeXaml = """
<ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
 <Style TargetType="ComboBoxItem">
  <Setter Property="OverridesDefaultStyle" Value="True"/>
  <Setter Property="Foreground" Value="{DynamicResource TextMain}"/>
  <Setter Property="Padding" Value="8,5"/>
  <Setter Property="Template">
   <Setter.Value>
    <ControlTemplate TargetType="ComboBoxItem">
     <Border x:Name="Bd" Background="Transparent" CornerRadius="5" Margin="3,1" Padding="{TemplateBinding Padding}">
      <ContentPresenter/>
     </Border>
     <ControlTemplate.Triggers>
      <Trigger Property="IsSelected" Value="True">
       <Setter TargetName="Bd" Property="Background" Value="{DynamicResource Hover}"/>
      </Trigger>
      <Trigger Property="IsHighlighted" Value="True">
       <Setter TargetName="Bd" Property="Background" Value="{DynamicResource BtnPrimary}"/>
       <Setter Property="Foreground" Value="White"/>
      </Trigger>
     </ControlTemplate.Triggers>
    </ControlTemplate>
   </Setter.Value>
  </Setter>
 </Style>
 <Style TargetType="ComboBox">
  <Setter Property="OverridesDefaultStyle" Value="True"/>
  <Setter Property="Foreground" Value="{DynamicResource TextMain}"/>
  <Setter Property="Margin" Value="4"/>
  <Setter Property="Padding" Value="8,6"/>
  <Setter Property="MinHeight" Value="34"/>
  <Setter Property="Template">
   <Setter.Value>
    <ControlTemplate TargetType="ComboBox">
     <Grid>
      <ToggleButton Focusable="False" IsTabStop="False" ClickMode="Press"
                    IsChecked="{Binding Path=IsDropDownOpen, Mode=TwoWay, RelativeSource={RelativeSource TemplatedParent}}">
       <ToggleButton.Template>
        <ControlTemplate TargetType="ToggleButton">
         <Border x:Name="Bd" Background="{DynamicResource Panel2}" BorderBrush="{DynamicResource Border}" BorderThickness="1" CornerRadius="8">
          <Path HorizontalAlignment="Right" VerticalAlignment="Center" Margin="0,0,12,0" Data="M 0 0 L 4 4 L 8 0 Z" Fill="{DynamicResource TextMuted}"/>
         </Border>
         <ControlTemplate.Triggers>
          <Trigger Property="IsMouseOver" Value="True">
           <Setter TargetName="Bd" Property="Background" Value="{DynamicResource Hover}"/>
          </Trigger>
         </ControlTemplate.Triggers>
        </ControlTemplate>
       </ToggleButton.Template>
      </ToggleButton>
      <ContentPresenter IsHitTestVisible="False" Margin="12,6,32,6" VerticalAlignment="Center" HorizontalAlignment="Left"
                        Content="{TemplateBinding SelectionBoxItem}"
                        ContentTemplate="{TemplateBinding SelectionBoxItemTemplate}"/>
      <Popup x:Name="PART_Popup" Placement="Bottom" IsOpen="{TemplateBinding IsDropDownOpen}"
             AllowsTransparency="True" Focusable="False" PopupAnimation="Slide">
       <Border Background="{DynamicResource Panel}" BorderBrush="{DynamicResource Border}" BorderThickness="1" CornerRadius="8" Margin="0,3,0,0" Padding="0,3"
               MinWidth="{Binding Path=ActualWidth, RelativeSource={RelativeSource TemplatedParent}}"
               MaxHeight="{TemplateBinding MaxDropDownHeight}">
        <ScrollViewer>
         <ItemsPresenter KeyboardNavigation.DirectionalNavigation="Contained"/>
        </ScrollViewer>
       </Border>
      </Popup>
     </Grid>
     <ControlTemplate.Triggers>
      <Trigger Property="IsEnabled" Value="False">
       <Setter Property="Opacity" Value="0.5"/>
      </Trigger>
     </ControlTemplate.Triggers>
    </ControlTemplate>
   </Setter.Value>
  </Setter>
 </Style>
</ResourceDictionary>
""";

    protected override void OnStartup(StartupEventArgs e)
    {
        // Show a readable message (and log it) instead of silently closing if something unexpected happens.
        DispatcherUnhandledException += (_, args) =>
        {
            AppLog.Error("Unhandled error: " + args.Exception);
            MessageBox.Show("Something went wrong:\n\n" + args.Exception.Message +
                            "\n\nDetails were saved to the log file (Overview tab > Open log file).",
                "NETFORGE", MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };

        // Colours first (dark or light, as saved last time), so everything created below finds its brushes.
        try
        {
            var saved = AppSettings.Load();
            AppTheme.Apply(!string.Equals(saved.Theme, "Light", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) { AppLog.Error("Theme could not be applied: " + ex); }

        try
        {
            var dict = (ResourceDictionary)XamlReader.Parse(DropdownThemeXaml);

            // Force-load both styles and build their templates once, here, so any problem throws NOW.
            var comboStyle = dict[typeof(ComboBox)] as Style ?? throw new InvalidOperationException("ComboBox style is missing.");
            var itemStyle = dict[typeof(ComboBoxItem)] as Style ?? throw new InvalidOperationException("ComboBoxItem style is missing.");
            var testCombo = new ComboBox { Style = comboStyle };
            testCombo.ApplyTemplate();
            var testItem = new ComboBoxItem { Style = itemStyle };
            testItem.ApplyTemplate();

            Resources.MergedDictionaries.Add(dict);
            AppLog.Info("Themed dropdown style loaded.");
        }
        catch (Exception ex)
        {
            AppLog.Error("Themed dropdown style could not be loaded; using readable light dropdowns. " + ex);
            UseLightDropdowns();
        }

        base.OnStartup(e);
    }

    /// <summary>Plain dropdowns with dark text on the normal light background, including the items in the list.</summary>
    private void UseLightDropdowns()
    {
        var dark = new SolidColorBrush(Color.FromRgb(0x10, 0x12, 0x16));

        var item = new Style(typeof(ComboBoxItem));
        item.Setters.Add(new Setter(Control.ForegroundProperty, dark));

        var combo = new Style(typeof(ComboBox));
        combo.Setters.Add(new Setter(Control.ForegroundProperty, dark));
        combo.Setters.Add(new Setter(FrameworkElement.MarginProperty, new Thickness(4)));
        combo.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(6)));
        combo.Setters.Add(new Setter(ItemsControl.ItemContainerStyleProperty, item));
        Resources[typeof(ComboBox)] = combo;
    }
}
