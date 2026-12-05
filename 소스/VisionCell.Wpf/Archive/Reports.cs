using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using PdfSharp.Drawing;
using PdfSharp.Pdf;

namespace VisionCell.Wpf.Archive;

internal static class Reports
{
    internal static readonly string[] PreviousLiveHeaders = [.. HistoryRow.LiveHeaders, "불량 사유", "검사 출처", "검사 식별자", "원본 JSON"];
    internal static readonly string[] ExportHeaders = [.. HistoryRow.LiveHeaders, "불량 사유", "검사 출처", "처리 위치", "검사 식별자", "원본 JSON"];
    private static readonly JsonSerializerOptions RecordJson = new() { IgnoreReadOnlyProperties = true };

    public static void WriteExcel(Stream stream, IReadOnlyList<HistoryRow> rows)
    {
        using (SpreadsheetDocument spreadsheetDocument = SpreadsheetDocument.Create(stream, SpreadsheetDocumentType.Workbook))
        {
            WorkbookPart workbookPart = spreadsheetDocument.AddWorkbookPart();
            WorkbookStylesPart workbookStylesPart = workbookPart.AddNewPart<WorkbookStylesPart>();
            CellFormats cellFormats = new CellFormats(new CellFormat(), new CellFormat
            {
                FontId = 1u,
                FillId = 2u,
                ApplyFont = true,
                ApplyFill = true
            }, new CellFormat
            {
                FontId = 2u,
                ApplyFont = true
            }, new CellFormat
            {
                FontId = 3u,
                ApplyFont = true
            }, new CellFormat
            {
                NumberFormatId = 164u,
                ApplyNumberFormat = true
            }, new CellFormat { NumberFormatId = 165u, ApplyNumberFormat = true })
            {
                Count = 6u
            };
            workbookStylesPart.Stylesheet = new Stylesheet(new NumberingFormats(new NumberingFormat
            {
                NumberFormatId = 164u,
                FormatCode = "hh:mm:ss"
            }, new NumberingFormat { NumberFormatId = 165u, FormatCode = "0.00# \"mm\"" })
            {
                Count = 2u
            }, new Fonts(Font("FF172D38", bold: false), Font("FFFFFFFF", bold: true), Font("FF176144", bold: true), Font("FFAC2934", bold: true))
            {
                Count = 4u
            }, new Fills(new Fill(new PatternFill
            {
                PatternType = PatternValues.None
            }), new Fill(new PatternFill
            {
                PatternType = PatternValues.Gray125
            }), new Fill(new PatternFill(new ForegroundColor
            {
                Rgb = "FF18664A"
            }, new BackgroundColor
            {
                Indexed = 64u
            })
            {
                PatternType = PatternValues.Solid
            }))
            {
                Count = 3u
            }, new Borders(new Border())
            {
                Count = 1u
            }, new CellStyleFormats(new CellFormat())
            {
                Count = 1u
            }, cellFormats, new CellStyles(new CellStyle
            {
                Name = "Normal",
                FormatId = 0u,
                BuiltinId = 0u
            })
            {
                Count = 1u
            });
            WorksheetPart worksheetPart = workbookPart.AddNewPart<WorksheetPart>();
            workbookPart.Workbook = new Workbook(new Sheets(new Sheet
            {
                Name = "실시간 판정 이력",
                SheetId = 1u,
                Id = workbookPart.GetIdOfPart(worksheetPart)
            }));
            using OpenXmlWriter openXmlWriter = OpenXmlWriter.Create(worksheetPart);
            openXmlWriter.WriteStartElement(new Worksheet());
            openXmlWriter.WriteElement(new SheetViews(new SheetView(new Pane
            {
                VerticalSplit = 1.0,
                TopLeftCell = "A2",
                State = PaneStateValues.Frozen,
                ActivePane = PaneValues.BottomLeft
            })
            {
                WorkbookViewId = 0u
            }));
            Columns columns = new Columns();
            double[] array = [15,32,13,17,22,15,16,54,18,52,62,20];
            for (int i = 0; i < array.Length; i++)
            {
                columns.Append(new Column
                {
                    Min = (uint)(i + 1),
                    Max = (uint)(i + 1),
                    Width = array[i],
                    Hidden = i == ExportHeaders.Length - 1,
                    CustomWidth = true
                });
            }
            openXmlWriter.WriteElement(columns);
            openXmlWriter.WriteStartElement(new SheetData());
            openXmlWriter.WriteStartElement(new Row
            {
                RowIndex = 1u,
                Height = 24.0,
                CustomHeight = true
            });
            for (int i = 0; i < ExportHeaders.Length; i++)
            {
                openXmlWriter.WriteElement(Label(ExportHeaders[i], 1u, $"{(char)('A' + i)}1"));
            }
            openXmlWriter.WriteEndElement();
            uint num = 1u;
            foreach (HistoryRow row in rows.Where(item => item.IsLive))
            {
                openXmlWriter.WriteStartElement(new Row
                {
                    RowIndex = (num += 1),
                    Height = 20.0,
                    CustomHeight = true
                });
                DateTime dateTime = new DateTime(row.Ticks);
                double num2 = dateTime.Hour * 3600 + dateTime.Minute * 60 + dateTime.Second;
                openXmlWriter.WriteElement(new Cell
                {
                    CellValue = new CellValue(num2 / 86400.0),
                    StyleIndex = 4u,
                    CellReference = $"A{num}"
                });
                openXmlWriter.WriteElement(Label(row.DisplayProductId, 0u, $"B{num}"));
                openXmlWriter.WriteElement(Label(row.Appearance, row.AppearanceFailed ? 3u : 0u, $"C{num}"));
                openXmlWriter.WriteElement(Millimeters((double?)(row.Cam2?.HeightMm ?? row.Thickness?.MeasuredValue), $"D{num}"));
                openXmlWriter.WriteElement(Label(row.HeightVerdict, row.HeightFailed ? 3u : 0u, $"E{num}"));
                openXmlWriter.WriteElement(Label(row.Verdict, row.Verdict == "정상" ? 2u : row.Verdict == "불량" ? 3u : 0u, $"F{num}"));
                openXmlWriter.WriteElement(Millimeters(row.Cam2?.DiameterMm, $"G{num}"));
                openXmlWriter.WriteElement(Label(row.DefectReason, 0u, $"H{num}"));
                openXmlWriter.WriteElement(Label(row.Cam2?.Source ?? row.Thickness?.Source ?? "CAM2", 0u, $"I{num}"));
                openXmlWriter.WriteElement(Label(row.ProcessingLocation, 0u, $"J{num}"));
                openXmlWriter.WriteElement(Label(row.Key, 0u, $"K{num}"));
                openXmlWriter.WriteElement(Label(JsonSerializer.Serialize(row, RecordJson), 0u, $"L{num}"));
                openXmlWriter.WriteEndElement();
            }
            openXmlWriter.WriteEndElement();
            openXmlWriter.WriteElement(new AutoFilter
            {
                Reference = $"A1:K{num}"
            });
            openXmlWriter.WriteEndElement();
        }
        static Cell Millimeters(double? value, string reference) => value is { } mm
            ? new Cell { CellValue = new CellValue(mm), StyleIndex = 5u, CellReference = reference }
            : Label("확인 불가", 0u, reference);

        static Font Font(string color, bool bold)
        {
            Font font = new Font();
            if (bold)
            {
                font.Append(new Bold());
            }
            font.Append(new FontSize
            {
                Val = 11.0
            }, new Color
            {
                Rgb = color
            }, new FontName
            {
                Val = "맑은 고딕"
            });
            return font;
        }
        static Cell Label(string text, uint style, string reference)
        {
            return new Cell(new InlineString(new Text(text)))
            {
                DataType = CellValues.InlineString,
                StyleIndex = style,
                CellReference = reference
            };
        }
    }

    public static void WritePdf(Stream stream, string day, IReadOnlyList<HistoryRow> rows)
    {
        rows = rows.Where(row => row.IsLive).ToArray();
        using PdfDocument pdfDocument = new PdfDocument();
        pdfDocument.Info.Title = day + " 일일 검사 보고서";
        pdfDocument.Info.Author = "모블공업(주)";
        XFont normal = new XFont("Malgun Gothic", 10.0);
        XFont font = new XFont("Malgun Gothic", 22.0, XFontStyleEx.Bold);
        XFont bold = new XFont("Malgun Gothic", 10.0, XFontStyleEx.Bold);
        XSolidBrush ink = new XSolidBrush(XColor.FromArgb(25, 43, 54));
        XSolidBrush good = new XSolidBrush(XColor.FromArgb(24, 104, 69));
        XSolidBrush bad = new XSolidBrush(XColor.FromArgb(158, 46, 51));
        XPen rule = new XPen(XColor.FromArgb(218, 225, 229), 0.6);
        XSolidBrush band = new XSolidBrush(XColor.FromArgb(242, 246, 247));
        int num = rows.Count((HistoryRow r) => r.Verdict == "정상");
        int num2 = Math.Max(1, (rows.Count + 21 - 1) / 21);
        double[] widths = [58, 145, 63, 77, 74, 68, 76, 208];
        for (int num3 = 0; num3 < num2; num3++)
        {
            PdfPage pdfPage = pdfDocument.AddPage();
            pdfPage.Width = XUnit.FromPoint(841.89);
            pdfPage.Height = XUnit.FromPoint(595.28);
            XGraphics g = XGraphics.FromPdfPage(pdfPage);
            try
            {
                g.DrawString("모블공업(주)", bold, ink, 36.0, 31.0);
                g.DrawString("일일 검사 보고서", font, ink, 36.0, 62.0);
                g.DrawString(day, bold, ink, new XRect(500.0, 32.0, 304.0, 34.0), XStringFormats.CenterRight);
                g.DrawString($"전체 {rows.Count:N0}건     정상 {num:N0}건     불량 {rows.Count(row => row.Verdict == "불량"):N0}건     대기 {rows.Count(row => row.Verdict == "대기"):N0}건", bold, ink, 36.0, 87.0);
                DrawRow(102.0, [.. HistoryRow.LiveHeaders, "처리 위치"], null);
                int num4 = num3 * 21;
                for (int num5 = num4; num5 < Math.Min(num4 + 21, rows.Count); num5++)
                {
                    DrawRow(122 + (num5 - num4) * 20, rows[num5].Cells, rows[num5]);
                }
                g.DrawString($"{num3 + 1} / {num2}", normal, ink, new XRect(36.0, 554.0, 769.0, 20.0), XStringFormats.CenterRight);
            }
            finally
            {
                if (g != null)
                {
                    ((IDisposable)g).Dispose();
                }
            }
            void DrawRow(double y, string[] cells, HistoryRow? row)
            {
                bool header = row is null;
                double num6 = 36.0;
                for (int i = 0; i < cells.Length; i++)
                {
                    XRect rect = new XRect(num6, y, widths[i], 20.0);
                    if (header)
                    {
                        g.DrawRectangle(band, rect);
                    }
                    XSolidBrush brush = i switch
                    {
                        2 when row?.AppearanceFailed == true => bad,
                        4 when row?.HeightFailed == true => bad,
                        5 when row is not null => row.Verdict == "정상" ? good : row.Verdict == "불량" ? bad : ink,
                        _ => ink
                    };
                    var cellFont = (header || i == 5) ? bold : normal;
                    string label = cells[i];
                    if (g.MeasureString(label, cellFont).Width > widths[i] - 10)
                    {
                        while (label.Length > 0 && g.MeasureString(label + "…", cellFont).Width > widths[i] - 10)
                            label = label[..^1];
                        label += "…";
                    }
                    g.DrawString(label, cellFont, brush, new XRect(num6 + 6.0, y, widths[i] - 10.0, 20.0), XStringFormats.CenterLeft);
                    num6 += widths[i];
                }
                g.DrawLine(rule, 36.0, y + 20.0, num6, y + 20.0);
            }
        }
        pdfDocument.Save(stream);
    }
}
