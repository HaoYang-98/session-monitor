using System.Windows.Controls;
using System.Windows.Markup;

namespace BrimDeck;

// The card-width calculation reserves 18 DIP, leaving at least 9 DIP on each
// side. Put the 6-DIP scrollbar in that gutter so scrolling never shifts the
// content centre relative to the summary or the expanded panel.
internal sealed class RemoteDashboardScrollViewer : ScrollViewer
{
    private static readonly ControlTemplate ViewportTemplate = (ControlTemplate)XamlReader.Parse("""
        <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="ScrollViewer">
          <Grid>
            <ScrollContentPresenter x:Name="PART_ScrollContentPresenter" CanContentScroll="{TemplateBinding CanContentScroll}"
                Content="{TemplateBinding Content}" ContentTemplate="{TemplateBinding ContentTemplate}" Margin="{TemplateBinding Padding}"/>
            <ScrollBar x:Name="PART_VerticalScrollBar" HorizontalAlignment="Right" Width="6" Margin="0,0,1,0" Orientation="Vertical"
                Visibility="{TemplateBinding ComputedVerticalScrollBarVisibility}" Maximum="{TemplateBinding ScrollableHeight}"
                ViewportSize="{TemplateBinding ViewportHeight}" Value="{Binding VerticalOffset, RelativeSource={RelativeSource TemplatedParent}, Mode=OneWay}"/>
          </Grid>
        </ControlTemplate>
        """);

    internal RemoteDashboardScrollViewer()
    {
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        CanContentScroll = false;
        PanningMode = PanningMode.VerticalOnly;
        Template = ViewportTemplate;
    }
}
