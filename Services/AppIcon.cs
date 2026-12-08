using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace LenoDrive.Services;

/// <summary>
/// Ícone do app desenhado em vetor: nuvem em dois tons de azul, chapada, no estilo do OneDrive.
/// Gera qualquer tamanho sem arquivos de imagem.
/// </summary>
internal static class AppIcon
{
    private static readonly Color Back = Color.Parse("#0364B8");
    private static readonly Color Front = Color.Parse("#1490DF");

    public static WindowIcon Create(int size = 128, ViewModels.SyncStatus status = ViewModels.SyncStatus.Idle)
    {
        using var bitmap = CreateBitmap(size, status);
        using var stream = new MemoryStream();
        bitmap.Save(stream, PngBitmapEncoderOptions.Default);
        stream.Position = 0;
        return new WindowIcon(stream);
    }

    public static Bitmap CreateBitmap(int size = 128, ViewModels.SyncStatus status = ViewModels.SyncStatus.Idle)
    {
        var bitmap = new RenderTargetBitmap(new PixelSize(size, size));
        using (var ctx = bitmap.CreateDrawingContext())
        {
            // Escala para o tamanho pedido e centraliza a nuvem (desenhada entre x 17–92, y 15–77)
            using (ctx.PushTransform(Matrix.CreateTranslation(-4.5, 4) * Matrix.CreateScale(size / 100.0, size / 100.0)))
                Draw(ctx);
            using (ctx.PushTransform(Matrix.CreateScale(size / 100.0, size / 100.0)))
                DrawBadge(ctx, status);
        }
        return bitmap;
    }

    /// <summary>Desenha numa grade de 100×100.</summary>
    private static void Draw(DrawingContext ctx)
    {
        // Nuvem de trás, mais escura e deslocada para cima/esquerda
        ctx.DrawGeometry(new SolidColorBrush(Back), null, Cloud(
            [(31, 46, 14), (50, 36, 21), (68, 45, 13)], left: 18, right: 81, top: 44, bottom: 58));

        // Nuvem da frente
        ctx.DrawGeometry(new SolidColorBrush(Front), null, Cloud(
            [(38, 62, 15), (60, 54, 20), (79, 64, 13)], left: 23, right: 92, top: 60, bottom: 77));

    }

    /// <summary>Selo no canto inferior direito: setas ao sincronizar, ✓ sincronizado, ‖ pausado, ! em erro.</summary>
    private static void DrawBadge(DrawingContext ctx, ViewModels.SyncStatus status)
    {
        if (status == ViewModels.SyncStatus.Idle) return;
        var center = new Point(76, 76);
        var error = status == ViewModels.SyncStatus.Error;
        var fill = status switch
        {
            ViewModels.SyncStatus.Error => Color.Parse("#E81123"),
            ViewModels.SyncStatus.Synced => Color.Parse("#2EA44F"),
            ViewModels.SyncStatus.Paused => Color.Parse("#F7A000"),
            _ => Colors.White,
        };
        ctx.DrawEllipse(new SolidColorBrush(fill),
            new Pen(new SolidColorBrush(Color.Parse("#141416")), 5), center, 22, 22);

        if (error)
        {
            var pen = new Pen(Brushes.White, 7, lineCap: PenLineCap.Round);
            ctx.DrawLine(pen, new Point(76, 63), new Point(76, 78));
            ctx.DrawEllipse(Brushes.White, null, new Point(76, 89), 4, 4);
            return;
        }

        var white = new Pen(Brushes.White, 7, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        if (status == ViewModels.SyncStatus.Synced)
        {
            ctx.DrawLine(white, new Point(66, 77), new Point(73, 84));
            ctx.DrawLine(white, new Point(73, 84), new Point(87, 69));
            return;
        }
        if (status == ViewModels.SyncStatus.Paused)
        {
            ctx.DrawLine(white, new Point(70, 67), new Point(70, 85));
            ctx.DrawLine(white, new Point(82, 67), new Point(82, 85));
            return;
        }

        // Duas setas em arco (sincronizando)
        var arrow = new Pen(new SolidColorBrush(Back), 6, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        var g = new StreamGeometry();
        using (var s = g.Open())
        {
            s.BeginFigure(new Point(64, 72), false);
            s.ArcTo(new Point(87, 69), new Size(12, 12), 0, false, SweepDirection.Clockwise);
            s.EndFigure(false);
            s.BeginFigure(new Point(80, 64), false);
            s.LineTo(new Point(87, 69));
            s.LineTo(new Point(89, 61));
            s.EndFigure(false);
            s.BeginFigure(new Point(88, 80), false);
            s.ArcTo(new Point(65, 83), new Size(12, 12), 0, false, SweepDirection.Clockwise);
            s.EndFigure(false);
            s.BeginFigure(new Point(72, 88), false);
            s.LineTo(new Point(65, 83));
            s.LineTo(new Point(63, 91));
            s.EndFigure(false);
        }
        ctx.DrawGeometry(null, arrow, g);
    }

    /// <summary>Nuvem = círculos (lóbulos) + base com cantos arredondados.</summary>
    private static Geometry Cloud((double X, double Y, double R)[] lobes, double left, double right, double top, double bottom)
    {
        var group = new GeometryGroup { FillRule = FillRule.NonZero };
        foreach (var (x, y, r) in lobes)
            group.Children.Add(new EllipseGeometry(new Rect(x - r, y - r, r * 2, r * 2)));
        var radius = (bottom - top) / 2;
        group.Children.Add(new RectangleGeometry(new Rect(left, top, right - left, bottom - top), radius, radius));
        return group;
    }

    /// <summary>Salva o ícone em PNG (para conferência e empacotamento).</summary>
    public static void Export(string path, int size, ViewModels.SyncStatus status = ViewModels.SyncStatus.Idle)
    {
        using var bitmap = CreateBitmap(size, status);
        bitmap.Save(path, PngBitmapEncoderOptions.Default);
    }
}
