using System.Windows;

namespace PatchStudio;

/// <summary>Extra properties for the number fields drawn by the "Number" style.</summary>
public static class Field
{
    public static readonly DependencyProperty UnitProperty = DependencyProperty.RegisterAttached("Unit", typeof(string), typeof(Field), new("s"));
    public static string GetUnit(DependencyObject o) => (string)o.GetValue(UnitProperty);
    public static void SetUnit(DependencyObject o, string value) => o.SetValue(UnitProperty, value);

    public static readonly DependencyProperty InvalidProperty = DependencyProperty.RegisterAttached("Invalid", typeof(bool), typeof(Field), new(false));
    public static bool GetInvalid(DependencyObject o) => (bool)o.GetValue(InvalidProperty);
    public static void SetInvalid(DependencyObject o, bool value) => o.SetValue(InvalidProperty, value);
}
