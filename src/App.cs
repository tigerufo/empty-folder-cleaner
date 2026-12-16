using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Threading;
[assembly: AssemblyTitle("空文件夹清理")]
[assembly: AssemblyProduct("空文件夹清理")]
[assembly: AssemblyVersion("1.3.0.0")]
namespace ClearFolders {
    // Windows shell IFileOpenDialog. Keep unused COM methods in vtable order.
    internal static class FolderPicker {
        [ComImport,Guid("D57C7288-D4AD-4768-BE02-9D969532D960"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface Dialog {
            [PreserveSig] int Show(IntPtr owner);
            void SetFileTypes(); void SetFileTypeIndex(); void GetFileTypeIndex(); void Advise(); void Unadvise();
            void SetOptions(uint flags); void GetOptions(out uint flags);
            void SetDefaultFolder(); void SetFolder(); void GetFolder(); void GetCurrentSelection(); void SetFileName(); void GetFileName();
            void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string text);
            void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string text);
            void SetFileNameLabel(); void GetResult(); void AddPlace(); void SetDefaultExtension(); void Close();
            void SetClientGuid(); void ClearClientData(); void SetFilter();
            void GetResults(out Items items); void GetSelectedItems();
        }
        [ComImport,Guid("B63EA76D-1F85-456F-A19C-48159EFA858B"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface Items {
            void BindToHandler(); void GetPropertyStore(); void GetPropertyDescriptionList(); void GetAttributes();
            void GetCount(out uint count); void GetItemAt(uint index,out Item item);
        }
        [ComImport,Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface Item {
            void BindToHandler(); void GetParent(); void GetDisplayName(uint mode,[MarshalAs(UnmanagedType.LPWStr)] out string path);
        }
        public static List<string> Pick(IntPtr owner) {
            var dialog=(Dialog)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7")));
            var paths=new List<string>(); Items items=null;
            try {
                uint flags; dialog.GetOptions(out flags);
                dialog.SetOptions(flags | 0x20u | 0x40u | 0x200u | 0x800u | 8u);
                dialog.SetTitle("添加文件夹 · 按住 Ctrl 或 Shift 可多选"); dialog.SetOkButtonLabel("添加到列表");
                int hr=dialog.Show(owner);
                if(hr==unchecked((int)0x800704C7)) return paths;
                Marshal.ThrowExceptionForHR(hr);
                dialog.GetResults(out items); uint count; items.GetCount(out count);
                for(uint i=0;i<count;i++) {
                    Item item; items.GetItemAt(i,out item);
                    try { string path; item.GetDisplayName(0x80058000u,out path); paths.Add(path); }
                    finally {Marshal.ReleaseComObject(item);}
                }
                return paths;
            } finally {if(items!=null) Marshal.ReleaseComObject(items); Marshal.ReleaseComObject(dialog);}
        }
    }
    public class Program {
        [STAThread] static void Main(string[] args) {
            try {
                var app=new Application();
                var ui=new Screen(Options.Location);
                if(args.Length==2 && args[0]=="--targets") {
                    ((TextBox)ui.Window.FindName("Folder")).Text=System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(args[1]));
                }
                app.Run(ui.Window);
            } catch (Exception e) { MessageBox.Show(e.GetBaseException().Message,"空文件夹清理 · 程序出错", MessageBoxButton.OK,MessageBoxImage.Error); }
        }
    }
    public class Screen {
        public readonly Window Window;
        readonly Options options;
        readonly string preferences;
        readonly TextBox folder;
        readonly ListBox list;
        readonly CheckBox recursive, cascade, automatic, all, include;
        readonly Button scan, delete;
        readonly DispatcherTimer timer=new DispatcherTimer();
        readonly ProgressBar bar;
        readonly bool admin=Categories.Administrator;
        bool ReviewRequired { get {return (options.Types & (Kind.System|Kind.Protected|Kind.Reserved))!=0;} }
        List<Entry> rows=new List<Entry>();
        Cleaner engine;
        CancellationTokenSource cancel;
        bool changing, cleaning, closeAfter, saveFailed, restored;
        int selected, available, total;
        volatile int count;
        T Get<T>(string name) where T:FrameworkElement {return (T)Window.FindName(name);}
        TextBlock Text(string name) {return Get<TextBlock>(name);}
        CheckBox Box(string name) {return Get<CheckBox>(name);}
        Button Btn(string name) {return Get<Button>(name);}
        void Show(string name, bool on) { Get<FrameworkElement>(name).Visibility=on ? Visibility.Visible : Visibility.Collapsed; }
        public Screen(string config) {
            preferences=config;
            options=Options.Load(config);
            using (var stream=typeof(Screen).Assembly.GetManifestResourceStream("Main.xaml")) Window=(Window)XamlReader.Load(stream);
            folder=Get<TextBox>("Folder"); list=Get<ListBox>("Results"); bar=Get<ProgressBar>("Progress");
            scan=Btn("Scan"); delete=Btn("Delete");
            recursive=Box("Recursive"); cascade=Box("Cascade"); automatic=Box("Auto"); all=Box("All");
            include=Box("IncludeRoots");
            Box("Protected").IsEnabled=admin;
            Btn("Elevate").Content=admin?"✓ 已是管理员":"以管理员身份重启";
            Btn("Elevate").IsEnabled=!admin;
            Btn("Elevate").Click+=Elevate;
            if(admin) Text("PathHint").Text="每行一个路径，可粘贴或点击添加";
            foreach(var kind in Categories.Values) Box(kind.ToString()).Click+=QuickChanged;
            Btn("EveryType").Click+=delegate {
                bool reset=Categories.Values.All(k=>Box(k.ToString()).IsEnabled==false || Box(k.ToString()).IsChecked==true);
                foreach(var kind in Categories.Values) Box(kind.ToString()).IsChecked=kind==Kind.Normal || (!reset && Box(kind.ToString()).IsEnabled);
                QuickChanged(null,null);
            };
            recursive.IsChecked=options.Recursive; cascade.IsChecked=options.Cascade;
            folder.Text=options.Last; restored=folder.Text.Length>0;
            folder.TextChanged+=delegate { if(cancel==null) {restored=false; automatic.IsChecked=false; Reset();} };
            folder.PreviewKeyDown+=async (s,e)=>{ if(e.Key==Key.Enter && Keyboard.Modifiers==ModifierKeys.Control && cancel==null) {e.Handled=true; await Start();} };
            recursive.Click+=QuickChanged; cascade.Click+=QuickChanged; include.Click+=QuickChanged;
            Btn("Reapply").Click+=delegate { ApplySelection(Kind.None,false,false); };
            Btn("Deselect").Click+=delegate { SelectRows(false); };
            automatic.Click+=delegate { UpdateSelection(); };
            Btn("Browse").Click+=Browse;
            Btn("Clear").Click+=delegate { folder.Clear(); options.Last=""; Persist(); folder.Focus(); };
            Btn("Settings").Click+=delegate { Settings(true); };
            Btn("Cancel").Click+=delegate { Settings(false); };
            Btn("Save").Click+=delegate {
                string previous=options.Exclusions;
                options.Remember=Box("Remember").IsChecked==true;
                options.Exclusions=Get<TextBox>("Exceptions").Text.Trim();
                if (!options.Remember) options.Last="";
                else if (engine!=null) options.Last=string.Join(Environment.NewLine,engine.Roots);
                Settings(false); Persist();
                if(previous!=options.Exclusions) {Reset(); Status("保留名单已变化，请重新扫描");}
                else Status("设置已更新");
            };
            Window.PreviewKeyDown+=delegate(object s,KeyEventArgs e) {
                if (e.Key!=Key.Escape) return;
                if (cancel!=null) Stop();
                else if (Get<Grid>("Overlay").IsVisible) Settings(false);
            };
            Window.PreviewDragOver+=delegate(object s,DragEventArgs e) {
                e.Effects=cancel==null && Get<Grid>("Main").IsEnabled && e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None; e.Handled=true;
            };
            Window.PreviewDrop+=delegate(object s,DragEventArgs e) {
                e.Handled=true;
                if (cancel!=null || !Get<Grid>("Main").IsEnabled) return;
                var paths=e.Data.GetData(DataFormats.FileDrop) as string[];
                if(paths!=null) AddPaths(paths.Where(Directory.Exists));
            };
            scan.Click+=async delegate { if(cancel!=null) Stop(); else await Start(); };
            delete.Click+=async delegate { await DeleteSelected(); };
            all.Click+=delegate { SelectRows(all.IsChecked==true); };
            Window.Closing+=delegate(object s,CancelEventArgs e) {
                if (cancel!=null) {e.Cancel=true; closeAfter=true; Stop();}
            };
            timer.Interval=TimeSpan.FromMilliseconds(130);
            timer.Tick+=delegate {
                if(cancel==null || cancel.IsCancellationRequested) return;
                if(cleaning) { bar.Value=count; Status("正在清理    "+count+" / "+total); }
                else Status("正在扫描    已检查 "+count+" 个目录");
            };
            Reset();
        }
        void Settings(bool open) {
            if(open) {
                Box("Remember").IsChecked=options.Remember;
                Get<TextBox>("Exceptions").Text=options.Exclusions;
            }
            Get<Grid>("Main").IsEnabled=!open; Show("Overlay",open);
            if (open) Box("Remember").Focus(); else Btn("Settings").Focus();
        }
        void Elevate(object sender,RoutedEventArgs e) {
            if(admin || cancel!=null) return;
            try {
                string targets=Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(folder.Text));
                if(targets.Length>29000) {Status("路径列表过长，请先以管理员身份启动，再粘贴路径。");return;}
                var start=new System.Diagnostics.ProcessStartInfo(Assembly.GetExecutingAssembly().Location) {
                    UseShellExecute=true, Verb="runas", WorkingDirectory=AppDomain.CurrentDomain.BaseDirectory,
                    Arguments="--targets \""+targets+"\""
                };
                using(var next=System.Diagnostics.Process.Start(start)) { if(next!=null) Window.Close(); }
            } catch(Win32Exception ex) {
                if(ex.NativeErrorCode==1223) Status("已取消管理员授权，仍以普通权限运行"); else Error(ex);
            } catch(Exception ex) {Error(ex);}
        }
        void Persist() { saveFailed=!options.Save(preferences); }
        void QuickChanged(object s,RoutedEventArgs e) {
            var before=options.Types;
            options.Recursive=recursive.IsChecked==true; options.Cascade=cascade.IsChecked==true;
            options.IncludeRoots=include.IsChecked==true;
            options.Types=Kind.None;
            foreach(var kind in Categories.Values) if(Box(kind.ToString()).IsChecked==true) options.Types|=kind;
            if(s==recursive || s==cascade) Persist();
            if(engine==null || s==recursive) {Reset(); return;}
            UpdatePresets(engine.HasDrive);
            ApplySelection(s==null ? Kind.None : before^options.Types,s==include,s==cascade);
        }
        void ApplySelection(Kind types,bool roots,bool parents) {
            if(engine==null || cancel!=null) return;
            changing=true;
            try { engine.ApplyPreset(options,types,roots,parents); }
            finally { changing=false; }
            selected=rows.Count(r=>r.Selected); UpdateSelection();
            Status("已更新勾选，未重新扫描。可继续逐项调整。");
        }
        void SelectRows(bool check) {
            changing=true;
            foreach(var r in rows) if(r.Available) { r.Pending=check; r.Selected=check; }
            changing=false; selected=check?available:0; UpdateSelection();
            Status(check?"已勾选全部可选结果，包括特殊类型和候选根目录。":"已取消全部勾选，点击“按类型勾选”可恢复。");
        }
        string[] Lines() {
            return folder.Text.Split('\r','\n').Select(s=>s.Trim()).Where(s=>s.Length>0).ToArray();
        }
        public void AddPaths(IEnumerable<string> paths) {
            if(cancel!=null) return;
            var incoming=paths.ToList();
            if(incoming.Count==0) {Status("请拖入一个或多个文件夹"); return;}
            var merged=new List<string>(); var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach(var path in (restored?new string[0]:Lines()).Concat(incoming)) {
                string value;
                try {value=Cleaner.Normalize(path);} catch(Exception) {value=path;}
                if(seen.Add(value)) merged.Add(value);
            }
            restored=false; folder.Text=string.Join(Environment.NewLine,merged);
            folder.CaretIndex=folder.Text.Length; folder.ScrollToEnd();
            Status("已添加目标，共 "+merged.Count+" 条路径");
        }
        void Browse(object s,RoutedEventArgs e) {
            try {var paths=FolderPicker.Pick(new WindowInteropHelper(Window).Handle); if(paths.Count>0) AddPaths(paths);}
            catch(Exception ex) {Error(ex);}
        }
        void Status(string message) {
            Text("Status").Text=message+(saveFailed?"   ·   设置未能保存到本机":""); Text("Status").ToolTip=Text("Status").Text;
        }
        void Empty(string title,string note) { Show("Empty",true); Text("EmptyTitle").Text=title; Text("EmptyText").Text=note; }
        void Reset() {
            engine=null; list.ItemsSource=null; rows=new List<Entry>(); selected=available=0;
            var lines=Lines(); bool drive=lines.Any(s=>Cleaner.IsDrive(s.Trim('"').Replace('/','\\')));
            Show("Hint",folder.Text.Length==0); Text("Skipped").Text="";
            Text("Targets").Text=lines.Length+" 条路径";
            UpdatePresets(drive);
            Empty("等待扫描","无需预选类型，扫描后可按类型补选或直接勾选某一行");
            Status(options.Types==Kind.None?"当前不预选任何目录，扫描后可自行勾选。":drive?"包含整盘目标，请先预览再删除。盘符始终保留。":ReviewRequired?"已包含敏感目录，请先预览。多个属性需要同时勾选。":restored?"已恢复上次路径。首次拖入或添加将替换这些路径。":"就绪"); UpdateSelection();
        }
        void UpdatePresets(bool drive) {
            automatic.IsEnabled=!drive && !ReviewRequired && options.Types!=Kind.None;
            if(!automatic.IsEnabled) automatic.IsChecked=false;
            Btn("EveryType").Content=Categories.Values.All(k=>!Box(k.ToString()).IsEnabled || Box(k.ToString()).IsChecked==true)?"仅普通":"全选可用";
            cascade.IsEnabled=options.Recursive || options.IncludeRoots;
        }
        void UpdateSelection() {
            bool idle=cancel==null;
            if(idle) scan.IsEnabled=true;
            Btn("Deselect").IsEnabled=idle && selected>0;
            Btn("Reapply").IsEnabled=idle && available>0;
            Text("Count").Text="可选  "+available;
            Text("Selected").Text="已选 "+selected+" 项";
            all.IsEnabled=idle && available>0;
            all.IsChecked=selected>0 && selected==available;
            delete.IsEnabled=idle && selected>0;
            delete.Content=selected>0 ? "删除所选（"+selected+"）" : "删除所选";
            Text("ScanLabel").Text=idle ? (automatic.IsChecked==true?"扫描并清理":engine==null?"开始扫描":"重新扫描") : "停止";
        }
        void RowChanged(object s, PropertyChangedEventArgs e) {
            if (changing) return;
            var row=(Entry)s;
            row.Pending=row.Selected;
            selected+=row.Selected?1:-1;
            if(!row.Selected) {
                changing=true;
                for(var p=row.Parent;p!=null;p=p.Parent) {
                    p.Pending=false;
                    if(p.Selected) {p.Selected=false;selected--;}
                }
                changing=false;
            }
            UpdateSelection(); Status("已按行调整。点击“删除所选”只处理当前勾选项。");
        }
        void Refresh() {
            available=rows.Count(r=>r.Available); selected=rows.Count(r=>r.Selected);
            int skipped=rows.Count(r=>!r.Available && !r.Done);
            Text("Skipped").Text=skipped>0?"跳过  "+skipped:"";
            list.ItemsSource=null; list.ItemsSource=rows;
            if(rows.Count==0) Empty("未发现空文件夹","当前扫描范围内没有可清理的目录"); else Show("Empty",false);
            UpdateSelection();
        }
        void Busy(bool value) {
            if(value) {cancel=new CancellationTokenSource(); timer.Start();}
            else { timer.Stop(); cancel.Dispose(); cancel=null; }
            folder.IsReadOnly=value; list.IsEnabled=Btn("Settings").IsEnabled=Btn("Browse").IsEnabled=Btn("Clear").IsEnabled=Get<Grid>("Quick").IsEnabled=!value;
            Get<Grid>("TypeBar").IsEnabled=!value; Btn("Elevate").IsEnabled=!value && !admin;
            scan.IsEnabled=true; Show("Progress",value); UpdateSelection();
            if(!value && closeAfter) Window.Close();
        }
        void Stop() { cancel.Cancel(); scan.IsEnabled=false; Status("正在停止，请稍候…"); }
        bool Confirm(string message,Kind types) {
            var paths=engine.Roots.OrderByDescending(Cleaner.IsDrive).ToList();
            string summary=string.Join("\n",paths.Take(6).Select(p=>p.Length>84?p.Substring(0,38)+" … "+p.Substring(p.Length-38):p));
            if(paths.Count>6) summary+="\n另有 "+(paths.Count-6)+" 条路径，详见目标列表。";
            if(engine.HasDrive) message+="\n包含整盘扫描结果，盘符本身始终保留。";
            message+="\n涉及类型　"+Categories.Label(types);
            if((types & (Kind.System|Kind.Reserved|Kind.Protected))!=0) message+="\n系统或软件可能依赖空目录。请确认已检查所选路径。";
            return MessageBox.Show(Window,message+"\n\n扫描范围共 "+paths.Count+" 个目标\n"+summary+"\n\n仅删除空目录，不进入回收站。是否继续？","确认永久删除",MessageBoxButton.YesNo,MessageBoxImage.Warning,MessageBoxResult.No)==MessageBoxResult.Yes;
        }
        void Error(Exception e) {
            string detail=e.GetBaseException().Message;
            Status("操作未完成，请检查路径或权限");
            if(!closeAfter) MessageBox.Show(Window,detail,"无法完成操作",MessageBoxButton.OK,MessageBoxImage.Information);
        }
        public async Task Start() {
            if (cancel!=null) return;
            if (string.IsNullOrWhiteSpace(folder.Text)) {Status("请先输入或选择目标文件夹"); folder.Focus(); return;}
            bool auto=automatic.IsChecked==true;
            Reset();
            try {
                engine=new Cleaner(folder.Text,options);
                automatic.IsChecked=false; UpdateSelection();
                restored=false; auto=auto && options.Types!=Kind.None && !engine.HasDrive && !ReviewRequired;
                if(auto && !Confirm("将重新扫描并自动删除符合预选条件的空目录。\n"+(options.Recursive?"包含子文件夹":"仅检查直接下级")+(options.Cascade?"，包括清理后变空的父目录。":"。")+(options.IncludeRoots?"\n所选根目录符合条件时也将删除。":"\n保留所选根目录。"),options.Types)) return;
                cleaning=false; count=0; bar.IsIndeterminate=true;
                Busy(true); Status("正在扫描…"); Empty("正在查找空文件夹","扫描期间可以随时停止");
                rows=await Task.Run(()=>engine.Scan(cancel.Token,n=>count=n));
                cancel.Token.ThrowIfCancellationRequested();
                options.Last=string.Join(Environment.NewLine,engine.Roots); Persist();
                foreach(var row in rows) row.PropertyChanged+=RowChanged;
                Refresh(); Status("已检查 "+engine.Visited+" 个目录。可调整上方类型或逐行勾选，无需重扫。");
                if (auto && selected>0) await Clean();
            } catch(OperationCanceledException) {Reset(); Status("扫描已停止，未执行删除");}
            catch(Exception e) {Reset(); Error(e);}
            finally {if(cancel!=null) Busy(false);}
        }
        async Task DeleteSelected() {
            if(cancel!=null || selected==0 || engine==null) return;
            int rootCount=rows.Count(r=>r.Selected && r.IsTarget);
            var actual=rows.Where(r=>r.Selected && r.Available).Aggregate(Kind.None,(mask,r)=>mask|r.Required);
            if(!Confirm("即将永久删除所选的 "+selected+" 个空目录。"+(rootCount>0?"\n其中包含 "+rootCount+" 个所选根目录。":""),actual)) return;
            Busy(true);
            try { await Clean(); } catch(Exception e) {Reset(); Error(e);} finally {Busy(false);}
        }
        async Task Clean() {
            var chosen=rows.Where(r=>r.Selected && r.Available).ToList();
            total=chosen.Count; count=0; cleaning=true; bar.IsIndeterminate=false; bar.Maximum=total; bar.Value=0;
            Status("正在清理…");
            var result=await Task.Run(()=>engine.Clean(chosen,cancel.Token,n=>count=n));
            changing=true; int done=0;
            foreach(var pair in result) {
                var row=pair.Key; row.Pending=row.Selected=false; row.Done=pair.Value==null;
                row.Available=!row.Done && row.IsParent && pair.Value=="目录仍有内容或下级目录未删除";
                row.Status=row.Done?"已删除":"已跳过"; row.Detail=pair.Value??"空目录已移除";
                if(row.Done) done++;
            }
            changing=false; Refresh();
            Status((cancel.IsCancellationRequested?"清理已停止":"清理完成")+"    已删除 "+done+" 个，跳过 "+(result.Count-done)+" 个"+(total>result.Count?"，未处理 "+(total-result.Count)+" 个":""));
        }
    }
}
