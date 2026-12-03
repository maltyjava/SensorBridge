using SensorBridge.App.ViewModels;
using SensorBridge.Core.Settings;

namespace SensorBridge.Tests;

public class SettingFieldTests
{
    private static List<SettingField> AllFields()
    {
        var settings = new AppSettings();
        var choices = new ChoiceProvider(() => settings);
        return typeof(AppSettings).GetProperties()
            .Where(p => p.PropertyType.IsClass && p.PropertyType != typeof(string) && p.GetIndexParameters().Length == 0)
            .Select(p => p.GetValue(settings)).OfType<object>()
            .SelectMany(s => SettingFieldFactory.Create(s, choices)).ToList();
    }

    [Fact]
    public void Every_number_can_be_changed()
    {
        var fields = AllFields().OfType<NumberField>().ToList();
        Assert.Contains(fields, f => f.IsInteger);
        Assert.Contains(fields, f => !f.IsInteger);
        foreach (var f in fields)
        {
            var target = f.Number + f.Step <= f.Maximum ? f.Number + f.Step : f.Number - f.Step;
            f.Number = target;
            Assert.Equal(target, f.Number);
            f.Number = null; // empty box keeps the value
            Assert.Equal(target, f.Number);
            f.Number = f.Maximum + 1;
            Assert.Equal(f.Maximum, f.Number);
        }
    }

    [Fact]
    public void Every_other_field_can_be_changed()
    {
        foreach (var f in AllFields())
        {
            switch (f)
            {
                case BoolField b: var was = b.IsOn; b.IsOn = !was; Assert.Equal(!was, b.IsOn); break;
                case TextField t: t.Text = "changed"; Assert.Equal("changed", t.Text); break;
                case ChoiceField { IsEnum: true } c:
                    foreach (var o in c.Options) { c.Selected = o; Assert.Equal(o, c.Selected); }
                    break;
                case ChoiceField c: c.Selected = "changed"; Assert.Equal("changed", c.Selected); break;
                case StringListField l: l.Text = "a\nb"; Assert.Equal(new[] { "a", "b" }, (IEnumerable<string>)l.Value!); break;
                case TableField t:
                    var n = t.Rows.Count; t.AddRowCommand.Execute(null); Assert.Equal(n + 1, t.Rows.Count);
                    t.SelectedRow = t.Rows[^1]; t.RemoveRowCommand.Execute(null); Assert.Equal(n, t.Rows.Count); break;
            }
        }
    }
}
