using System.Collections.ObjectModel;
using Jiehe.Algocade.Core.Models;

namespace Jiehe.Algocade.Desktop.ViewModels;

public sealed class LabelCatalogViewModel : ObservableObject
{
    private readonly Func<string> read;
    private readonly Action<string> select;
    private readonly Func<bool> enabled;
    private readonly Action save;
    private readonly Action<Exception> error;
    private readonly int maximum;
    private string newValue="";
    public string Title {get;}
    public ObservableCollection<string> Options {get;}
    public string Selected {get=>read();set{if(enabled()&&value is not null){select(value);Changed(nameof(Selected));}}}
    public string NewValue {get=>newValue;set=>Set(ref newValue,value);}
    public DelegateCommand AddCommand {get;}
    public DelegateCommand RenameCommand {get;}
    public DelegateCommand DeleteCommand {get;}
    public LabelCatalogViewModel(string title,ObservableCollection<string> options,Func<string> read,Action<string> select,Func<bool> enabled,Action save,Action<Exception> error,int maximum)
    {
        Title=title;Options=options;this.read=read;this.select=select;this.enabled=enabled;this.save=save;this.error=error;this.maximum=maximum;
        AddCommand=new(()=>Edit("add"),enabled);RenameCommand=new(()=>Edit("rename"),enabled);DeleteCommand=new(()=>Edit("delete"),enabled);
    }
    public void Refresh(){Changed(nameof(Selected));AddCommand.Refresh();RenameCommand.Refresh();DeleteCommand.Refresh();}
    private void Edit(string operation)
    {
        if(!enabled())return;
        string[] before=Options.ToArray();string selected=Selected;
        try
        {
            if(operation=="delete")
            {
                if(Options.Count<=1)throw new ArgumentException($"{Title}至少保留一项。");
                if(!Options.Remove(selected))throw new ArgumentException("请先选择要删除的选项。");
                select(Options[0]);
            }
            else
            {
                string value=NewValue.Trim();CaptureLabels.ValidatePart(value,Title,maximum);
                if(Options.Any(x=>string.Equals(x,value,StringComparison.OrdinalIgnoreCase)))throw new ArgumentException($"{Title}中已存在“{value}”。");
                if(operation=="add")
                {if(Options.Count>=50)throw new ArgumentException("每类最多保留50项。");Options.Add(value);}
                else
                {int index=Options.IndexOf(selected);if(index<0)throw new ArgumentException("请先选择要改名的选项。");Options[index]=value;}
                select(value);
            }
            save();NewValue="";
        }
        catch(Exception ex)
        {
            Options.Clear();foreach(string value in before)Options.Add(value);select(selected);error(ex);
        }
        finally{Refresh();}
    }
}
