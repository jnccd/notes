using Avalonia.Data.Converters;
using Avalonia.Media.Transformation;
using System;
using System.Globalization;

namespace NotesAvalonia.Converters;

/// <summary>
/// Rotation for the note expand arrow: the triangle points right when the note is collapsed and
/// down when it is expanded - a quarter turn. The value is a <see cref="TransformOperations"/> so the
/// Svg can animate between the two with a TransformOperationsTransition (see MainView.axaml).
/// </summary>
public class ExpandRotationConverter : IValueConverter
{
    static readonly TransformOperations Collapsed = TransformOperations.Parse("rotate(0deg)");
    static readonly TransformOperations Expanded = TransformOperations.Parse("rotate(90deg)");

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return value is bool b && b ? Expanded : Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}
