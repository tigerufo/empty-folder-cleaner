using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using ClearFolders;
class GuiTest {
    static Window w;
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string caption);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
    [DllImport("user32.dll")] static extern IntPtr GetDlgItem(IntPtr window,int id);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr window,uint msg,IntPtr wparam,IntPtr lparam);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetWindowText(IntPtr window, System.Text.StringBuilder text,int size);
    static bool ConfirmOwnTest(string target) {
        uint pid;
        IntPtr dialog=FindWindowEx(IntPtr.Zero,IntPtr.Zero,"#32770","确认永久删除");
        if(dialog==IntPtr.Zero || GetWindowThreadProcessId(dialog,out pid)==0 || pid!=System.Diagnostics.Process.GetCurrentProcess().Id) return false;
        IntPtr label=IntPtr.Zero;
        while((label=FindWindowEx(dialog,label,"Static",null))!=IntPtr.Zero) {
            var title=new System.Text.StringBuilder(2048); GetWindowText(label,title,2048);
            if(title.ToString().Contains(Path.GetFullPath(target)) && GetDlgItem(dialog,6)!=IntPtr.Zero)
                return PostMessage(GetDlgItem(dialog,6),0xF5,IntPtr.Zero,IntPtr.Zero);
        }
        return false;
    }
    static async Task ActionTest(string id,string sample) {
        var reply=Task.Run(async delegate {
            for(int i=0;i<100;i++){await Task.Delay(50); if(ConfirmOwnTest(sample)) return true;} return false;
        });
        Click(id);
        if(!await reply) throw new Exception("test confirmation not observed");
        for (int i=0;i<200 && !((Button)w.FindName("Settings")).IsEnabled;i++) await Task.Delay(30);
        Console.WriteLine(((TextBlock)w.FindName("Status")).Text);
    }
    static void LayoutCheck() {
        w.UpdateLayout();
        foreach(string id in new[]{"Folder","Browse","Scan","Recursive","Cascade","IncludeRoots","Auto","Results","Delete","Empty","Settings","Elevate","Normal","Hidden","ReadOnly","System","Reserved","Protected","EveryType"}) {
            var el=(FrameworkElement)w.FindName(id);
            var pos=el.TranslatePoint(new Point(0,0),(UIElement)w.Content);
            Console.WriteLine("{0}: {1} {2}x{3}",id,pos,el.ActualWidth,el.ActualHeight);
            if(el.IsVisible && (el.ActualWidth==0 || el.ActualHeight==0 || pos.Y+el.ActualHeight>((FrameworkElement)w.Content).ActualHeight+1)) throw new Exception(id+" clipped");
        }
        var last=(FrameworkElement)w.FindName("Protected"); var button=(Button)w.FindName("EveryType");
        if(last.TranslatePoint(new Point(last.ActualWidth,0),button).X>0) throw new Exception("category buttons overlap");
    }
    static void Shot(string name) {
        w.UpdateLayout(); var view=(FrameworkElement)w.Content;
        var image=new RenderTargetBitmap((int)view.ActualWidth,(int)view.ActualHeight,96,96,PixelFormats.Pbgra32);
        image.Render(view); var encoder=new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(image));
        using (var stream=File.Create("check/"+name+".png")) encoder.Save(stream);
    }
    static void Click(string id) { ((Button)w.FindName(id)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); }
    [STAThread] static int Main() {
        try {
            var app=new Application(); string home=Path.GetFullPath("check/ui-"+Guid.NewGuid().ToString("N"));
            var ui=new Screen(home+"/config.txt"); w=ui.Window;
            w.ShowInTaskbar=false; w.ShowActivated=false; w.Left=-5000; w.Top=-5000; w.WindowStartupLocation=WindowStartupLocation.Manual;
            w.ContentRendered+=async delegate {
                try {
                    Shot("start"); LayoutCheck(); Click("Settings"); Shot("settings"); Click("Cancel");
                    w.Width=770; w.Height=575; await Task.Delay(100); LayoutCheck(); w.Width=900; w.Height=666;
                    string sample=home+"/演示"; Directory.CreateDirectory(sample+"/资料/旧项目"); Directory.CreateDirectory(sample+"/临时文档"); Directory.CreateDirectory(sample+"/.git");
                    ((TextBox)w.FindName("Folder")).Text=sample;
                    await ui.Start(); Shot("results");
                    var list=(ListBox)w.FindName("Results"); Console.WriteLine("rows="+list.Items.Count);
                    if(list.Items.Count!=5 || list.Items.Cast<Entry>().Count(x=>x.Selected)!=3 || !((Button)w.FindName("Delete")).IsEnabled) throw new Exception("scan failed");
                    foreach(Entry r in list.Items) if(r.Available) r.Selected=false;
                    if(((Button)w.FindName("Delete")).IsEnabled) throw new Exception("selection incorrect");
                    foreach(Entry r in list.Items) if(r.Relative=="临时文档") r.Selected=true;
                    await ActionTest("Delete",sample);
                    if(Directory.Exists(sample+"/临时文档") || !Directory.Exists(sample+"/资料/旧项目")) throw new Exception("manual delete failed");
                    ((CheckBox)w.FindName("Auto")).IsChecked=true;
                    await ActionTest("Scan",sample);
                    if(Directory.Exists(sample+"/资料") || !Directory.Exists(sample+"/.git") || ((CheckBox)w.FindName("Auto")).IsChecked==true) throw new Exception("auto clean failed");
                    Click("Clear");
                    var input=(TextBox)w.FindName("Folder");
                    input.Text=Path.GetPathRoot(home);
                    if(((CheckBox)w.FindName("Auto")).IsEnabled) throw new Exception("drive safety");
                    Click("Clear");
                    string one=Directory.CreateDirectory(home+"/甲").FullName, two=Directory.CreateDirectory(home+"/乙").FullName;
                    Directory.CreateDirectory(two+"/子目录");
                    ui.AddPaths(new[]{one,two,two});
                    if(input.LineCount>2 || !input.Text.Contains(one) || !input.Text.Contains(two)) throw new Exception("multiple paths");
                    var roots=(CheckBox)w.FindName("IncludeRoots"); roots.IsChecked=true; roots.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                    await ui.Start(); if(list.Items.Count!=3) throw new Exception("root preview");
                    await ActionTest("Delete",one);
                    if(Directory.Exists(one) || Directory.Exists(two)) throw new Exception("batch root deletion");
                    Console.WriteLine("GUI BATCH PASS");
                    Click("Clear"); Click("EveryType");
                    var protect=(CheckBox)w.FindName("Protected");
                    if(protect.IsEnabled!=Categories.Administrator || protect.IsChecked!=Categories.Administrator || ((CheckBox)w.FindName("Auto")).IsEnabled) throw new Exception("admin and review checks");
                    Click("EveryType");
                    var normal=(CheckBox)w.FindName("Normal"); var hidden=(CheckBox)w.FindName("Hidden");
                    if(normal.IsChecked!=true || hidden.IsChecked==true) throw new Exception("normal preset");
                    string types=Directory.CreateDirectory(home+"/类别").FullName;
                    Directory.CreateDirectory(types+"/常规"); Directory.CreateDirectory(types+"/隐藏"); File.SetAttributes(types+"/隐藏",FileAttributes.Hidden);
                    input.Text=types; await ui.Start();
                    var cached=list.ItemsSource;
                    var hiddenRow=list.Items.Cast<Entry>().Single(r=>r.Category=="隐藏");
                    if(!hiddenRow.Available || hiddenRow.Selected) throw new Exception("hidden row should be offered");
                    normal.IsChecked=false; normal.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                    if(list.ItemsSource!=cached || list.Items.Count!=3 || !((Button)w.FindName("Scan")).IsEnabled || ((Button)w.FindName("Delete")).IsEnabled) throw new Exception("filter should keep preview");
                    hidden.IsChecked=true; hidden.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                    if(list.ItemsSource!=cached || !hiddenRow.Selected || list.Items.Cast<Entry>().Count(r=>r.Selected)!=1) throw new Exception("hidden only preview");
                    Click("Deselect"); if(hiddenRow.Selected) throw new Exception("deselect failed");
                    Click("Reapply"); if(!hiddenRow.Selected) throw new Exception("reapply failed");
                    hidden.IsChecked=false; hidden.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                    if(hiddenRow.Selected || list.ItemsSource!=cached) throw new Exception("uncheck failed");
                    await ui.Start(); cached=list.ItemsSource;
                    if(list.Items.Count!=3 || list.Items.Cast<Entry>().Any(r=>r.Selected)) throw new Exception("zero preset");
                    hiddenRow=list.Items.Cast<Entry>().Single(r=>r.Category=="隐藏");
                    list.ScrollIntoView(hiddenRow); list.UpdateLayout();
                    var holder=(ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(hiddenRow);
                    var cb=FindBox(holder);
                    if(cb==null || !cb.IsEnabled) throw new Exception("row checkbox unavailable");
                    cb.SetCurrentValue(CheckBox.IsCheckedProperty,true); w.UpdateLayout();
                    if(!hiddenRow.Selected || !((Button)w.FindName("Delete")).IsEnabled) throw new Exception("row binding");
                    await ActionTest("Delete",types);
                    if(Directory.Exists(types+"/隐藏") || !Directory.Exists(types+"/常规")) throw new Exception("hidden only deletion");
                    normal.IsChecked=true; normal.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                    if(!hiddenRow.Done || hiddenRow.Selected || list.ItemsSource!=cached || list.Items.Cast<Entry>().Count(r=>r.Selected)!=2) throw new Exception("same results after deletion");
                    await ActionTest("Delete",types);
                    if(Directory.Exists(types)) throw new Exception("second batch after scan");
                    Console.WriteLine("GUI CATEGORIES PASS");
                    Click("Settings"); ((CheckBox)w.FindName("Remember")).IsChecked=false; Click("Save");
                    if(Options.Load(home+"/config.txt").Remember || list.Items.Count!=3) throw new Exception("settings failed");
                    Console.WriteLine("GUI PASS"); app.Shutdown(0);
                } catch(Exception e) { Console.WriteLine(e); app.Shutdown(1); }
            };
            return app.Run(w);
        } catch(Exception e) { Console.WriteLine(e); return 1; }
    }
    static CheckBox FindBox(DependencyObject node) {
        if(node==null || node is CheckBox) return node as CheckBox;
        for(int i=0;i<VisualTreeHelper.GetChildrenCount(node);i++) {
            var found=FindBox(VisualTreeHelper.GetChild(node,i)); if(found!=null) return found;
        }
        return null;
    }
}
