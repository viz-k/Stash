using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace ClipboardManager.UI;

internal sealed class MatchText : TextBlock
{
    public static readonly DependencyProperty ValueProperty=DependencyProperty.Register(
        nameof(Value),typeof(string),typeof(MatchText),new PropertyMetadata("",Changed));
    public static readonly DependencyProperty QueryProperty=DependencyProperty.Register(
        nameof(Query),typeof(string),typeof(MatchText),new PropertyMetadata("",Changed));
    public string Value { get=>(string)GetValue(ValueProperty); set=>SetValue(ValueProperty,value); }
    public string Query { get=>(string)GetValue(QueryProperty); set=>SetValue(QueryProperty,value); }

    static void Changed(DependencyObject sender,DependencyPropertyChangedEventArgs args)
    {
        var block=(MatchText)sender;
        var value=block.Value ?? "";
        var query=block.Query ?? "";
        if(query.Length==0 || !value.Contains(query,StringComparison.OrdinalIgnoreCase))
        {
            block.Inlines.Clear();
            block.Text=value;
            return;
        }
        int start=0;
        block.Inlines.Clear();
        if(query.Length>0)
        {
            int index;
            while((index=value.IndexOf(query,start,StringComparison.OrdinalIgnoreCase))>=0)
            {
                if(index>start) block.Inlines.Add(new Run(value[start..index]));
                block.Inlines.Add(new Run(value.Substring(index,query.Length))
                {
                    Background=SystemParameters.HighContrast ? SystemColors.HighlightBrush : Brushes.LemonChiffon,
                    Foreground=SystemParameters.HighContrast ? SystemColors.HighlightTextBrush : Brushes.Black
                });
                start=index+query.Length;
            }
        }
        if(start<value.Length) block.Inlines.Add(new Run(value[start..]));
    }
}
