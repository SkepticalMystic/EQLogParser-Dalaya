using Syncfusion.Windows.PropertyGrid;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;

namespace EQLogParser
{
  internal class PatternEditor : BaseTypeEditor
  {
    private PatternInputControl _control;

    // P4: set in Attach() so BundleGenerated/CategoryRegexGenerated can write bundle
    // fields directly to the model and trigger a property-grid refresh without owning
    // the grid. See memory project-trigger-spell-picker.
    private TriggerPropertyModel _triggerModel;
    private bool _isPatternField;

    public void SetForeground(string foreground) => _control?.SetForeground(foreground);

    public override void Attach(PropertyViewItem property, PropertyItem info)
    {
      var binding = new Binding("Value")
      {
        Mode = info.CanWrite ? BindingMode.TwoWay : BindingMode.OneWay,
        Source = info,
        ValidatesOnExceptions = true,
        ValidatesOnDataErrors = true,
        UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged
      };

      BindingOperations.SetBinding(_control, PatternInputControl.PatternProperty, binding);

      // P4: only the Pattern-field editor enables bundle mode and holds the model ref.
      _isPatternField = info.Name == "Pattern";
      _triggerModel = _isPatternField ? info.SelectedObject as TriggerPropertyModel : null;
      _control.EnableBundleMode = _isPatternField;

      var bindName = info.Name switch
      {
        "Pattern" => "UseRegex",
        "PreviousPattern" => "PreviousUseRegex",
        "EndEarlyPattern" => "EndUseRegex",
        "EndEarlyPattern2" => "EndUseRegex2",
        "EndEarlyPattern3" => "EndUseRegex3",
        "ClosePattern" => "UseCloseRegex",
        _ => null
      };

      if (bindName != null)
      {
        binding = new Binding(bindName)
        {
          Mode = info.CanWrite ? BindingMode.TwoWay : BindingMode.OneWay,
          Source = info.SelectedObject,
          ValidatesOnExceptions = true,
          ValidatesOnDataErrors = true,
        };

        BindingOperations.SetBinding(_control, PatternInputControl.UseRegexProperty, binding);
      }
    }

    public override object Create(PropertyInfo _) => Create();
    public override object Create(PropertyDescriptor _) => Create();

    private object Create()
    {
      if (_control != null)
      {
        return _control;
      }

      _control = new PatternInputControl();
      _control.BundleGenerated += BundleGenerated;
      _control.CategoryRegexGenerated += CategoryRegexGenerated;
      return _control;
    }

    private async void BundleGenerated(SpellPickerDialog.TriggerBundle b)
    {
      if (_triggerModel == null)
      {
        return;
      }

      // Pattern/UseRegex are already applied by PatternInputControl itself.
      _triggerModel.PreviousPattern           = b.PreviousPattern;
      _triggerModel.PreviousLineWindowSeconds = b.PreviousLineWindowSeconds;
      _triggerModel.TimerType                 = b.TimerType;
      _triggerModel.DurationSeconds           = b.DurationSeconds;
      _triggerModel.EndEarlyPattern           = b.EndEarlyPattern;
      _triggerModel.EndEarlyPattern2          = b.EndEarlyPattern2;
      _triggerModel.AltTimerName              = b.AltTimerName;

      // Overlay: update both the persisted ID list and the UI binding
      if (b.OverlayId != null)
      {
        if (!_triggerModel.SelectedOverlays.Contains(b.OverlayId))
        {
          _triggerModel.SelectedOverlays.Add(b.OverlayId);
        }

        var item = _triggerModel.SelectedTimerOverlays?
                     .FirstOrDefault(x => x.Value == b.OverlayId);
        if (item != null)
        {
          item.IsChecked = true;
        }
        else if (_triggerModel.SelectedTimerOverlays == null)
        {
          // New trigger not yet loaded via TriggerUtil.Copy — build the collection now.
          var all = await TriggerStateDB.Instance.GetAllOverlays();
          _triggerModel.SelectedTimerOverlays = new ObservableCollection<ComboBoxItemDetails>(
            all.Select(o => new ComboBoxItemDetails
            {
              IsChecked = o.Id == b.OverlayId,
              Text  = o.Name,
              Value = o.Id
            }));
        }
      }

      RefreshPropertyGrid();
    }

    private void CategoryRegexGenerated(SpellPickerDialog.CategoryRegex r)
    {
      if (_triggerModel == null)
      {
        return;
      }

      // P5: category regex — Pattern/UseRegex already applied; leaves all timer fields alone.
      _triggerModel.SpellNameLookup = r.SpellNameLookup;
      RefreshPropertyGrid();
    }

    // Walk the visual tree to find the containing PropertyGrid and force it to
    // re-read all values from the model via the null/re-set pattern.
    private void RefreshPropertyGrid()
    {
      DependencyObject parent = VisualTreeHelper.GetParent(_control);
      while (parent != null)
      {
        if (parent is PropertyGrid pg)
        {
          var obj = pg.SelectedObject;
          pg.SelectedObject = null;
          pg.SelectedObject = obj;
          break;
        }
        parent = VisualTreeHelper.GetParent(parent);
      }
    }

    public override bool ShouldPropertyGridTryToHandleKeyDown(Key key)
    {
      return false;
    }

    public override void Detach(PropertyViewItem property)
    {
      _triggerModel = null;
      _isPatternField = false;

      if (_control != null)
      {
        _control.BundleGenerated -= BundleGenerated;
        _control.CategoryRegexGenerated -= CategoryRegexGenerated;
        BindingOperations.ClearAllBindings(_control);
        _control = null;
      }
    }
  }
}
