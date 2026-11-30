using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Arbeitshelfer;

/// <summary>
/// Einträge einer Liste per Ziehen am Griff umsortieren. Die Liste ordnet sich schon während
/// des Ziehens live um; gespeichert wird über das CollectionChanged der Quelle.
/// </summary>
public static class Umsortieren
{
    public static void Aktivieren<T>(ItemsControl liste, ObservableCollection<T> quelle) where T : class
    {
        liste.AllowDrop = true;
        liste.DragOver += (_, e) =>
        {
            e.Handled = true;
            if (e.Data.GetData(typeof(T)) is not T gezogen)
            {
                e.Effects = DragDropEffects.None;
                return;
            }
            e.Effects = DragDropEffects.Move;

            if (EintragUnterMaus<T>(liste, e) is not T ziel || ReferenceEquals(ziel, gezogen)) return;
            int von = quelle.IndexOf(gezogen), nach = quelle.IndexOf(ziel);
            if (von < 0 || nach < 0 || von == nach) return;

            // Erst tauschen, wenn die Maus über die Mitte des Ziels hinaus ist – sonst flackert es
            // bei unterschiedlich hohen Einträgen hin und her.
            if (liste.ItemContainerGenerator.ContainerFromItem(ziel) is FrameworkElement zelle)
            {
                var y = e.GetPosition(zelle).Y;
                if (nach > von && y < zelle.ActualHeight / 2) return;
                if (nach < von && y > zelle.ActualHeight / 2) return;
            }
            quelle.Move(von, nach);
        };
        liste.Drop += (_, e) => e.Handled = true;
    }

    /// <summary>Am Griff (DataContext = Eintrag) das Ziehen starten.</summary>
    public static void Starten<T>(FrameworkElement griff) where T : class
    {
        if (griff.DataContext is T eintrag)
            DragDrop.DoDragDrop(griff, new DataObject(typeof(T), eintrag), DragDropEffects.Move);
    }

    private static T? EintragUnterMaus<T>(ItemsControl liste, DragEventArgs e) where T : class
    {
        var element = liste.InputHitTest(e.GetPosition(liste)) as DependencyObject;
        while (element is not null && !ReferenceEquals(element, liste))
        {
            if (element is FrameworkElement { DataContext: T eintrag }) return eintrag;
            element = element is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(element)
                : LogicalTreeHelper.GetParent(element);
        }
        return null;
    }
}
