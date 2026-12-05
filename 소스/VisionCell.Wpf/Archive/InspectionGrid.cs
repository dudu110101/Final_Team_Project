using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;

namespace VisionCell.Wpf.Archive;

public sealed class InspectionGrid : DataGrid
{
    public bool RecentOnly { get; set; }

    private static DynamicResourceExtension Color(string key)
    {
        return new DynamicResourceExtension("Console" + key + "Brush");
    }

    internal void ShowDates(bool show)
    {
        DataGridTextColumn dataGridTextColumn = (DataGridTextColumn)Columns[0];
        dataGridTextColumn.Binding = new Binding(show ? "ShortDateTime" : "Time")
        {
            Mode = BindingMode.OneWay
        };
        dataGridTextColumn.Header = (show ? "검사 일시" : "시각");
    }

    protected override void OnInitialized(EventArgs e)
    {
        base.OnInitialized(e);
        CanUserResizeColumns = false;
        CanUserResizeRows = false;
        CanUserSortColumns = false;
        CanUserReorderColumns = false;
        CanUserDeleteRows = false;
        CanUserAddRows = false;
        AutoGenerateColumns = false;
        IsReadOnly = true;
        SelectionMode = DataGridSelectionMode.Single;
        HeadersVisibility = DataGridHeadersVisibility.Column;
        SetResourceReference(Control.BackgroundProperty, "ConsolePanelBrush");
        SetResourceReference(Control.ForegroundProperty, "ConsoleInkBrush");
        SetResourceReference(Control.BorderBrushProperty, "ConsoleGridLineBrush");
        SetResourceReference(DataGrid.VerticalGridLinesBrushProperty, "ConsoleGridLineBrush");
        SetResourceReference(DataGrid.HorizontalGridLinesBrushProperty, "ConsoleGridLineBrush");
        BorderThickness = new Thickness(1.0);
        GridLinesVisibility = DataGridGridLinesVisibility.All;
        ColumnHeaderHeight = 29.0;
        RowHeight = 29.0;
        FontSize = 15.0;
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        VerticalScrollBarVisibility = ((!RecentOnly) ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled);
        Style style = new Style(typeof(DataGridColumnHeader));
        style.Setters.Add(new Setter(Control.BackgroundProperty, Color("Band")));
        style.Setters.Add(new Setter(Control.ForegroundProperty, Color("Ink")));
        style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(RecentOnly ? 3 : 8, 0.0, 4.0, 0.0)));
        if (RecentOnly)
        {
            style.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Center));
        }
        style.Setters.Add(new Setter(Control.BorderBrushProperty, Color("GridLine")));
        style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(0.0, 0.0, 1.0, 1.0)));
        style.Setters.Add(new Setter(Control.FontWeightProperty, FontWeights.Normal));
        ColumnHeaderStyle = style;
        Style style2 = new Style(typeof(DataGridRow));
        style2.Setters.Add(new Setter(Control.BackgroundProperty, Color("Panel")));
        style2.Setters.Add(new Setter(Control.ForegroundProperty, Color("Ink")));
        if (!RecentOnly)
        {
            style2.Setters.Add(new Setter(FrameworkElement.ToolTipProperty, new Binding("DateTimeLabel")));
        }
        DataTrigger dataTrigger = new DataTrigger
        {
            Binding = new Binding("Verdict"),
            Value = "불량"
        };
        dataTrigger.Setters.Add(new Setter(Control.BackgroundProperty, Color("RejectRow")));
        style2.Triggers.Add(dataTrigger);
        RowStyle = style2;
        Style style3 = new Style(typeof(DataGridCell));
        style3.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(0.0)));
        style3.Setters.Add(new Setter(Control.ForegroundProperty, Color("Ink")));
        Trigger trigger = new Trigger
        {
            Property = DataGridCell.IsSelectedProperty,
            Value = true
        };
        trigger.Setters.Add(new Setter(Control.BackgroundProperty, Color("Highlight")));
        trigger.Setters.Add(new Setter(Control.ForegroundProperty, Color("Ink")));
        style3.Triggers.Add(trigger);
        CellStyle = style3;
        string[] fields = ["Time", nameof(HistoryRow.DisplayProductId), "Appearance", "MeasuredHeight", "HeightVerdict", "Verdict"];
        string[] headers = HistoryRow.LiveHeaders[..fields.Length];
        int verdictColumn = 5;
        double[] array2 = RecentOnly ? [0.9, 1.5, 1.2, 1.5, 1.1, 1.65] : [0.8, 1.45, 0.8, 1.0, 0.8, 0.8];
        for (int i = 0; i < fields.Length; i++)
        {
            Style style4 = new Style(typeof(TextBlock));
            style4.Setters.Add(new Setter(FrameworkElement.MarginProperty, new Thickness(RecentOnly ? 3 : 12, 0.0, 4.0, 0.0)));
            if (RecentOnly)
            {
                style4.Setters.Add(new Setter(TextBlock.TextAlignmentProperty, TextAlignment.Center));
            }
            style4.Setters.Add(new Setter(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center));
            if (i == verdictColumn)
            {
                style4.Setters.Add(new Setter(Control.ForegroundProperty, Color("Good")));
                DataTrigger dataTrigger2 = new DataTrigger
                {
                    Binding = new Binding(fields[i]),
                    Value = "불량"
                };
                dataTrigger2.Setters.Add(new Setter(Control.ForegroundProperty, Color("Bad")));
                style4.Triggers.Add(dataTrigger2);
            }
            if (i is 2 or 4)
            {
                var failure = new DataTrigger
                {
                    Binding = new Binding(RecentOnly ? i == 2 ? "Appearance" : "HeightVerdict" :
                        i == 2 ? nameof(HistoryRow.AppearanceFailed) : nameof(HistoryRow.HeightFailed)),
                    Value = RecentOnly ? "불량" : true
                };
                failure.Setters.Add(new Setter(TextBlock.ForegroundProperty, Color("Bad")));
                style4.Triggers.Add(failure);
            }
            if (RecentOnly && i == verdictColumn)
            {
                Columns.Add(new DataGridTemplateColumn
                {
                    Header = headers[i],
                    CellTemplate = (DataTemplate)FindResource("RecentVerdictLink"),
                    Width = new DataGridLength(array2[i], DataGridLengthUnitType.Star)
                });
                continue;
            }
            Columns.Add(new DataGridTextColumn
            {
                Header = headers[i],
                Binding = new Binding(fields[i]) { Mode = BindingMode.OneWay },
                Width = new DataGridLength(array2[i], DataGridLengthUnitType.Star),
                ElementStyle = style4
            });
        }
        if (!RecentOnly)
        {
            return;
        }
        SizeChanged += (object _, SizeChangedEventArgs _) =>
        {
            RowHeight = Math.Max(16.0, Math.Floor((ActualHeight - ColumnHeaderHeight - 4.0) / 4.0));
        };
        MouseDoubleClick += (object _, MouseButtonEventArgs e2) =>
        {
            if (ItemsControl.ContainerFromElement(this, e2.OriginalSource as DependencyObject) is DataGridRow { Item: Cam2Inspection })
            {
                MainWindow.Cam2HistoryCommand.Execute(null, this);
            }
        };
        PreviewKeyDown += (object _, KeyEventArgs e2) =>
        {
            if (e2.Key == Key.Enter && SelectedItem is Cam2Inspection)
            {
                e2.Handled = true;
                MainWindow.Cam2HistoryCommand.Execute(null, this);
            }
        };
    }

}
