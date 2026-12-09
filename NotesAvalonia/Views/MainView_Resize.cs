using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.LogicalTree;

namespace NotesAvalonia.Views;

enum DragType
{
    Normal,
    ResizeBottomRight,
    ResizeBottomLeft,
    ResizeTopRight,
    ResizeTopLeft,
}

public partial class MainView : UserControl
{
    Point dragPointerSauce, dragGlobalPointerSauce, dragWindowSizeSauce;
    PixelPoint dragWindowPosSauce;
    DragType dragType = DragType.Normal;
    bool isChangingSizeOrPos = false;

    private void WindowBorder_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!Globals.IsDesktop || !e.Properties.IsLeftButtonPressed)
            return;

        var window = (Parent as Window)!;

        dragPointerSauce = e.GetPosition(window);
        dragGlobalPointerSauce = e.GetPosition(window) + window.Position.ToPoint(1);
        dragWindowPosSauce = window.Position;
        dragWindowSizeSauce = new Point(window.Width, window.Height);

        var borderSize = 12;

        if (dragPointerSauce.X >= window.Width - borderSize && dragPointerSauce.Y >= window.Height - borderSize)
            dragType = DragType.ResizeBottomRight;
        else if (dragPointerSauce.X <= borderSize && dragPointerSauce.Y >= window.Height - borderSize)
            dragType = DragType.ResizeBottomLeft;
        else if (dragPointerSauce.X >= window.Width - borderSize && dragPointerSauce.Y <= borderSize)
            dragType = DragType.ResizeTopRight;
        else if (dragPointerSauce.X <= borderSize && dragPointerSauce.Y <= borderSize)
            dragType = DragType.ResizeTopLeft;
        else
            dragType = DragType.Normal;

        isChangingSizeOrPos = dragPointerSauce.X <= borderSize || dragPointerSauce.Y <= borderSize || dragPointerSauce.X >= window.Width - borderSize || dragPointerSauce.X >= window.Height - borderSize;
    }

    private void WindowBorder_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        isChangingSizeOrPos = false;
    }

    private void Border_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (!Globals.IsDesktop)
            return;
        if (e.Properties.IsLeftButtonPressed == false)
            isChangingSizeOrPos = false;
        if (!isChangingSizeOrPos)
            return;

        var window = (this.Parent as Window)!;
        var newPos = e.GetPosition(window) + window.Position.ToPoint(1);
        var deltaX = dragGlobalPointerSauce.X - newPos.X;
        var deltaY = dragGlobalPointerSauce.Y - newPos.Y;

        double width = window.Width, height = window.Height;

        if (dragType == DragType.ResizeBottomRight)
        {
            width = Math.Max(Globals.MinWindowSize.X, dragWindowSizeSauce.X - deltaX);
            height = Math.Max(Globals.MinWindowSize.Y, dragWindowSizeSauce.Y - deltaY);
            window.Width = width;
            window.Height = height;
        }
        else if (dragType == DragType.ResizeBottomLeft)
        {
            width = Math.Max(Globals.MinWindowSize.X, dragWindowSizeSauce.X + deltaX / window.RenderScaling);
            height = Math.Max(Globals.MinWindowSize.Y, dragWindowSizeSauce.Y - deltaY);
            window.Width = width;
            window.Height = height;
            window.Position = new PixelPoint((int)(-deltaX), (int)(0)) + dragWindowPosSauce;
        }
        else if (dragType == DragType.ResizeTopLeft)
        {
            width = Math.Max(Globals.MinWindowSize.X, dragWindowSizeSauce.X + deltaX / window.RenderScaling);
            height = Math.Max(Globals.MinWindowSize.Y, dragWindowSizeSauce.Y + deltaY / window.RenderScaling);
            window.Width = width;
            window.Height = height;
            window.Position = new PixelPoint((int)(-deltaX), (int)(-deltaY)) + dragWindowPosSauce;
        }
        else if (dragType == DragType.ResizeTopRight)
        {
            width = Math.Max(Globals.MinWindowSize.X, dragWindowSizeSauce.X - deltaX);
            height = Math.Max(Globals.MinWindowSize.Y, dragWindowSizeSauce.Y + deltaY / window.RenderScaling);
            window.Width = width;
            window.Height = height;
            window.Position = new PixelPoint((int)(0), (int)(-deltaY)) + dragWindowPosSauce;
        }
        else if (dragType == DragType.Normal)
            window.Position = new PixelPoint((int)(-deltaX), (int)(-deltaY)) + dragWindowPosSauce;

        UpdateInternalUISize(window);
        SyncWindowClip(window);
    }

    private void UpdateInternalUISize(Window window)
    {
        if (!OperatingSystem.IsWindows())
            return;

        var rootBorder = this.GetLogicalDescendants().OfType<Border>().FirstOrDefault(x => x.Name == "WindowBorder");
        rootBorder!.Width = window.Width * 1.115;
        rootBorder!.Height = window.Height * 1.115;
    }

    /// <summary>
    /// Rounds the window to the same shape as its background. Derived from the actual client size
    /// rather than the values of the current resize drag: any size change (custom resize, DPI change,
    /// restore from config) must re-sync it, otherwise a stale clip that is larger than the window
    /// stops rounding the corners.
    /// </summary>
    void SyncWindowClip(Window window)
    {
        var size = window.ClientSize;
        if (size.Width <= 0 || size.Height <= 0)
            return;

        window.Clip = new Avalonia.Media.RectangleGeometry
        {
            Rect = new Avalonia.Rect(0, 0, size.Width, size.Height),
            RadiusX = Globals.WindowBorderRadius,
            RadiusY = Globals.WindowBorderRadius
        };
    }
}