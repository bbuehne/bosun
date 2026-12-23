using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace Bosun.Tests.UI.Accessibility;

/// <summary>
/// Reads a style the way the high-contrast rule is meant to hold (bs-4shq): a hard-coded colour may only
/// apply when <c>SystemParameters.HighContrast</c> is false, and a hard-coded colour in the style's own
/// setters must have a high-contrast trigger that replaces it.
/// </summary>
internal static class HighContrastGuards
{
    private static readonly DependencyProperty[] ColourProperties =
    [
        Control.ForegroundProperty, Control.BackgroundProperty, Control.BorderBrushProperty,
        TextBlock.ForegroundProperty, TextBlock.BackgroundProperty,
        Border.BackgroundProperty, Border.BorderBrushProperty,
        System.Windows.Documents.TextElement.ForegroundProperty,
    ];

    public static IEnumerable<string> Problems(string where, Style style)
    {
        var replacedInHighContrast = new HashSet<DependencyProperty>();
        foreach (var trigger in style.Triggers)
        {
            if (HighContrastCondition(trigger) == true)
            {
                foreach (var setter in SettersOf(trigger))
                {
                    replacedInHighContrast.Add(setter.Property);
                }
            }
        }

        foreach (var setter in style.Setters.OfType<Setter>().Where(IsHardCodedColour))
        {
            if (!replacedInHighContrast.Contains(setter.Property))
            {
                yield return $"{where}: {setter.Property.Name} is a fixed colour with nothing to replace it in a high-contrast theme";
            }
        }

        foreach (var trigger in style.Triggers)
        {
            var guard = HighContrastCondition(trigger);
            foreach (var setter in SettersOf(trigger).Where(IsHardCodedColour))
            {
                if (guard != false)
                {
                    yield return $"{where}: a trigger sets {setter.Property.Name} to a fixed colour without requiring SystemParameters.HighContrast to be false";
                }
            }
        }
    }

    private static bool IsHardCodedColour(Setter setter) =>
        ColourProperties.Contains(setter.Property) && setter.Value is Brush;

    private static IEnumerable<Setter> SettersOf(TriggerBase trigger) => trigger switch
    {
        DataTrigger t => t.Setters.OfType<Setter>(),
        MultiDataTrigger t => t.Setters.OfType<Setter>(),
        Trigger t => t.Setters.OfType<Setter>(),
        MultiTrigger t => t.Setters.OfType<Setter>(),
        _ => [],
    };

    /// <summary>True if the trigger fires only in a high-contrast theme, false if only outside one, null if it
    /// does not look at the theme.</summary>
    private static bool? HighContrastCondition(TriggerBase trigger)
    {
        switch (trigger)
        {
            case DataTrigger t:
                return Matches(t.Binding, t.Value);
            case MultiDataTrigger multi:
                foreach (var condition in multi.Conditions)
                {
                    if (Matches(condition.Binding, condition.Value) is { } found)
                    {
                        return found;
                    }
                }

                return null;
            default:
                return null;
        }
    }

    // WPF turns {Binding Path=(SystemParameters.HighContrast)} into the path "(0)" whose one parameter is the
    // static property itself.
    private static bool? Matches(BindingBase binding, object? value) =>
        binding is Binding { Path: { } path } && path.PathParameters.OfType<System.Reflection.PropertyInfo>()
            .Any(p => p.DeclaringType == typeof(SystemParameters) && p.Name == nameof(SystemParameters.HighContrast))
            ? string.Equals(value?.ToString(), "True", StringComparison.OrdinalIgnoreCase)
            : null;
}
