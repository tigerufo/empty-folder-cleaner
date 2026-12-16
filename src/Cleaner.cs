using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace ClearFolders {
    [Flags] public enum Kind { None=0, Normal=1, Hidden=2, ReadOnly=4, System=8, Reserved=16, Protected=32 }
    public static class Categories {
        public static readonly Kind[] Values={Kind.Normal,Kind.Hidden,Kind.ReadOnly,Kind.System,Kind.Reserved,Kind.Protected};
        static readonly string[] labels={"普通","隐藏","只读","系统属性","保留名单","受保护路径"};
        public static string Label(Kind kinds) {
            return string.Join("、",labels.Where((s,i)=>(kinds & Values[i])!=0));
        }
        public static bool Administrator {
            get { using(var user=WindowsIdentity.GetCurrent()) return new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator); }
        }
    }
    public sealed class Options {
        public bool Recursive = true, Cascade = true, Remember = true, IncludeRoots;
        public Kind Types=Kind.Normal;
        public string Exclusions = ".git; .svn", Last = "";
        public HashSet<string> Names() {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string s in Exclusions.Split(';','；',',','，','\r','\n'))
                if (s.Trim().Length > 0) set.Add(s.Trim());
            return set;
        }
        public static string Location { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClearFolders", "options.txt"); } }
        public static Options Load(string file) {
            try {
                var a = File.ReadAllLines(file);
                if (a.Length >= 7 && (a[0] == "CF1" || a[0] == "CF2")) return new Options {
                    Recursive = bool.Parse(a[1]), Cascade = bool.Parse(a[2]),
                    Remember = bool.Parse(a[4]), Exclusions = a[5], Last = bool.Parse(a[4]) ? string.Join(Environment.NewLine,a.Skip(6)) : ""
                };
            } catch (Exception) { }
            return new Options();
        }
        public bool Save(string file) {
            try {
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                File.WriteAllLines(file, new [] {"CF2", Recursive.ToString(), Cascade.ToString(), "True", Remember.ToString(), Exclusions.Replace('\n',';').Replace('\r',';'), Remember ? Last : ""});
                return true;
            } catch (Exception) { return false; }
        }
    }
    public sealed class Entry : INotifyPropertyChanged {
        public string Full {get; set;}
        public string Relative {get; set;}
        public bool IsTarget {get; internal set;}
        public Kind Type {get; internal set;}
        public Kind Ancestors {get; internal set;}
        public Kind Required {get {return Type|Ancestors;} }
        public string Category {get {return Categories.Label(Type)+(Ancestors==Kind.None?"":" · 上级含"+Categories.Label(Ancestors));} }
        public bool IsParent {get; internal set;}
        internal Entry Parent;
        internal bool Blocked, Pending;
        internal string BasePath;
        public string Detail {get; set;}
        public bool Available {get; set;}
        public bool Done {get; set;}
        public string Status {get; set;}
        internal string Id;
        bool selected;
        public bool Selected { get {return selected;} set {
            if (selected == value || (value && !Available)) return;
            selected = value;
            var changed = PropertyChanged;
            if (changed != null) changed(this, new PropertyChangedEventArgs("Selected"));
        } }
        public event PropertyChangedEventHandler PropertyChanged;
    }
    // Open each component without following links. Deny moves or renames while its children are in use.
    internal static class NativeDirectory {
        [StructLayout(LayoutKind.Sequential)] struct Info {
            public uint Attributes, CreatedLo, CreatedHi, AccessLo, AccessHi, WriteLo, WriteHi,
                Volume, SizeHi, SizeLo, Links, IndexHi, IndexLo;
        }
        [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
        static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint mode, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError=true)]
        static extern bool GetFileInformationByHandle(SafeFileHandle handle, out Info info);
        [DllImport("kernel32.dll", SetLastError=true)]
        static extern bool SetFileInformationByHandle(SafeFileHandle handle, int kind, ref byte data, uint size);
        [DllImport("kernel32.dll", SetLastError=true,EntryPoint="SetFileInformationByHandle")]
        static extern bool SetDispositionEx(SafeFileHandle handle, int kind, ref uint flags, uint size);
        public static SafeFileHandle Open(string path, bool deleting, out string id, out FileAttributes attr) {
            var handle = CreateFile(path, deleting ? 0x10080u : 0x80u, 3, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
            try {
                Info info;
                if (handle.IsInvalid || !GetFileInformationByHandle(handle, out info)) throw new Win32Exception(Marshal.GetLastWin32Error());
                attr = (FileAttributes)info.Attributes;
                if ((attr & FileAttributes.ReparsePoint) != 0) throw new IOException("已跳过链接、挂载点或云端占位目录");
                if ((attr & FileAttributes.Directory) == 0) throw new IOException("路径不是文件夹");
                id = string.Format("{0:X8}{1:X8}{2:X8}{3:X8}{4:X8}", info.Volume, info.IndexHi, info.IndexLo, info.CreatedHi, info.CreatedLo);
                return handle;
            } catch { handle.Dispose(); throw; }
        }
        public static void RemoveEmpty(SafeFileHandle directory, bool readOnly) {
            // FileDispositionInfo on a directory is non-recursive. Windows rejects a nonempty directory.
            byte remove = 1;
            if (SetFileInformationByHandle(directory, 4, ref remove, 1)) return;
            int error=Marshal.GetLastWin32Error();
            if(readOnly && error==5) {
                // Windows 10+: request removal without changing persistent folder attributes or ACLs.
                uint flags=0x11;
                if(SetDispositionEx(directory,21,ref flags,4)) return;
                error=Marshal.GetLastWin32Error();
            }
            throw new Win32Exception(error);
        }
    }
    public sealed class Cleaner {
        readonly Options opt;
        readonly HashSet<string> excluded;
        readonly List<Entry> rows = new List<Entry>();
        static readonly StringComparer Paths=StringComparer.OrdinalIgnoreCase;
        readonly HashSet<string> targets=new HashSet<string>(Paths);
        readonly bool admin=Categories.Administrator;
        readonly HashSet<string> reached=new HashSet<string>(Paths);
        readonly Dictionary<string,string> identities=new Dictionary<string,string>(Paths);
        public readonly List<string> Roots=new List<string>();
        public bool HasDrive { get {return Roots.Any(IsDrive);} }
        static readonly string[] protectedPaths = new [] {Environment.GetFolderPath(Environment.SpecialFolder.Windows), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), Environment.GetEnvironmentVariable("ProgramW6432"), Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)};
        static readonly HashSet<string> systemNames=new HashSet<string>(new[]{"Windows","Program Files","Program Files (x86)","ProgramData","$Recycle.Bin","System Volume Information","Recovery","Boot","Windows.old","WindowsApps","Config.Msi","$WinREAgent"},Paths);
        public static bool IsDrive(string path) {return path.Length==3 && path[1]==':' && path[2]=='\\';}
        public int Visited {get; private set;}
        public Cleaner(string input, Options options) {
            opt = new Options { Recursive=options.Recursive, Cascade=options.Cascade, Types=options.Types, Exclusions=options.Exclusions, IncludeRoots=options.IncludeRoots };
            if ((opt.Types & Kind.Protected)!=0 && !admin) throw new UnauthorizedAccessException("清理受保护路径前，请先以管理员身份重启。");
            excluded = opt.Names();
            foreach(string line in input.Split('\r','\n')) {
                if (string.IsNullOrWhiteSpace(line)) continue;
                var path=Normalize(line);
                if(targets.Add(path)) Roots.Add(path);
            }
            if(Roots.Count==0) throw new ArgumentException("请添加至少一个目录。");
        }
        public static string Normalize(string input) {
            var text = input.Trim().Trim('"').Replace('/','\\');
            if (text.Length < 3 || text[1] != ':' || text[2] != '\\' || !char.IsLetter(text[0]) || text.IndexOf(':',2) >= 0)
                throw new ArgumentException("请选择本机文件夹，或输入以盘符开头的完整路径。");
            foreach (string part in text.Substring(3).Split('\\')) ValidateName(part);
            var path=Path.GetFullPath(text).TrimEnd('\\');
            return path.Length==2 ? path+"\\" : path;
        }
        static string Prefix(string path) {return IsDrive(path)?path:path+"\\";}
        Kind Scope(string path) {
            if(IsDrive(path)) return Kind.None;
            string[] parts=path.Substring(3).Split('\\');
            Kind kind=parts.Any(excluded.Contains)?Kind.Reserved:Kind.None;
            if(systemNames.Contains(parts[0]) || parts.Contains("AppData",Paths)) return kind|Kind.Protected;
            foreach(string p in protectedPaths) if(!string.IsNullOrEmpty(p) && Prefix(path).StartsWith(p+"\\",StringComparison.OrdinalIgnoreCase)) return kind|Kind.Protected;
            return kind;
        }
        static Kind Classify(Kind scope,FileAttributes attr) {
            if((attr & FileAttributes.Hidden)!=0) scope|=Kind.Hidden;
            if((attr & FileAttributes.System)!=0) scope|=Kind.System;
            if((attr & FileAttributes.ReadOnly)!=0) scope|=Kind.ReadOnly;
            return scope==Kind.None?Kind.Normal:scope;
        }
        void CheckAccess(Kind type) {
            if(!admin && (type & Kind.Protected)!=0) throw new UnauthorizedAccessException("受保护路径，请以管理员身份重启后扫描");
        }
        const Kind Inherited=Kind.Hidden|Kind.System;
        static void ValidateName(string part) {
            if (part.EndsWith(".",StringComparison.Ordinal) || part.EndsWith(" ",StringComparison.Ordinal) || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new IOException("路径中含有不支持的名称，请选择其他文件夹。");
        }
        static bool Expected(Exception e) { return e is IOException || e is UnauthorizedAccessException || e is Win32Exception || e is System.Security.SecurityException || e is ArgumentException || e is NotSupportedException; }
        class Guard : IDisposable {
            public List<SafeFileHandle> Handles = new List<SafeFileHandle>();
            public Kind Type;
            public void Dispose() { for (int i=Handles.Count-1;i>=0;i--) Handles[i].Dispose(); }
        }
        Guard LockRoot(string root,bool initial,bool deleting) {
            var g = new Guard();
            try {
                Kind scope=Scope(root); CheckAccess(scope);
                string path=Path.GetPathRoot(root), id=""; FileAttributes attr;
                if(IsDrive(root)) {
                    if(deleting) throw new IOException("不能删除磁盘本身");
                    g.Handles.Add(NativeDirectory.Open(root,false,out id,out attr));
                }
                foreach (string name in root.Substring(path.Length).Split(new[]{'\\'},StringSplitOptions.RemoveEmptyEntries)) {
                    path = Path.Combine(path,name);
                    bool last=Paths.Equals(path,root);
                    g.Handles.Add(NativeDirectory.Open(path,last && deleting,out id,out attr));
                    if(last) g.Type=Classify(scope,attr);
                }
                if (!initial && identities[root] != id) throw new IOException("所选文件夹已变化，请重新扫描。");
                if(initial) identities[root]=id;
                return g;
            } catch { g.Dispose(); throw; }
        }
        public List<Entry> Scan(CancellationToken token, Action<int> progress) {
            rows.Clear(); reached.Clear(); identities.Clear(); Visited=0;
            foreach(var root in Roots.OrderBy(p=>p.Length)) {
                token.ThrowIfCancellationRequested();
                if(reached.Contains(root)) continue;
                try {
                    using(var guard=LockRoot(root,true,false)) Visit(root,root,identities[root],guard.Type,Kind.None,0,token,progress);
                } catch(Exception e) {
                    if(!Expected(e)) throw;
                    Add(root,root,null,e.Message,false,Scope(root));
                }
            }
            var parents=new Dictionary<string,Entry>(Paths);
            foreach(var r in rows) if(r.Available && r.IsParent) parents[r.Full]=r;
            foreach(var r in rows) if(r.Available) parents.TryGetValue(Path.GetDirectoryName(r.Full),out r.Parent);
            ApplyPreset(opt);
            return new List<Entry>(rows);
        }
        // Rows are in postorder. Only preselect parents whose children are also selected or removed.
        public void ApplyPreset(Options preset,Kind changed=Kind.None,bool roots=false,bool cascade=false) {
            foreach(var row in rows) row.Blocked=false;
            foreach(var r in rows) {
                if(r.Done) continue;
                bool affected=(changed==Kind.None && !roots && !cascade) || (r.Required & changed)!=0 || (roots && r.IsTarget) || (cascade && r.IsParent);
                if(affected) r.Pending=r.Available && (r.Required & ~preset.Types)==0 && (!r.IsTarget || preset.IncludeRoots) && (!r.IsParent || preset.Cascade);
                if(!affected && r.Selected) r.Pending=true;
                r.Selected=r.Pending && !r.Blocked;
                if(!r.Selected && r.Parent!=null) r.Parent.Blocked=true;
            }
        }
        void Add(string root,string path, string id, string reason, bool parent,Kind type,Kind ancestors=Kind.None) {
            bool target=targets.Contains(path), ok=id!=null;
            if(target) reached.Add(path);
            rows.Add(new Entry { BasePath=root,Full=path,Type=type,Ancestors=ancestors,IsParent=parent,Relative=path==root ? "" : path.Substring(Prefix(root).Length), IsTarget=target,Id=id, Available=ok,
                Status=ok ? (target?"所选根目录":parent ? "清空后可删" : "空文件夹") : "已跳过", Detail=reason });
        }
        bool Visit(string root,string path, string id, Kind type,Kind ancestors,int depth, CancellationToken token, Action<int> progress) {
            token.ThrowIfCancellationRequested();
            bool target=targets.Contains(path);
            if(target) reached.Add(path);
            progress(++Visited);
            bool clean=true, hasChildren=false;
            foreach (FileSystemInfo item in new DirectoryInfo(path).EnumerateFileSystemInfos()) {
                token.ThrowIfCancellationRequested();
                if ((item.Attributes & FileAttributes.Directory)==0) {clean=false; continue;}
                hasChildren=true;
                if (!target && !opt.Recursive) return false;
                string sub=Path.Combine(path,item.Name);
                Kind scope=Scope(sub);
                Kind childType=Classify(scope,item.Attributes);
                try {
                    ValidateName(item.Name);
                    CheckAccess(childType);
                    if (depth>=250) throw new IOException("目录层级过深");
                    string childId; FileAttributes attr;
                    using (NativeDirectory.Open(sub,false,out childId,out attr)) {
                        childType=Classify(scope,attr); CheckAccess(childType);
                        if (!Visit(root,sub,childId,childType,ancestors|(type & Inherited),depth+1,token,progress)) clean=false;
                    }
                } catch (Exception e) {
                    if (!Expected(e)) throw;
                    clean=false; Add(root,sub,null,e.Message,false,childType);
                }
            }
            clean = clean && !IsDrive(path);
            if (clean) Add(root,path,id,hasChildren ? "仅当下级目录全部移除后才会删除" : "扫描时不含任何文件或文件夹",hasChildren,type,ancestors);
            return clean;
        }
        void DeleteVerified(Entry row,Kind type,SafeFileHandle handle) {
            string path=row.Full;
            CheckAccess(type);
            if(type!=row.Type) throw new IOException("目录属性已改变，请重新扫描");
            if(IsDrive(path)) throw new IOException("不能删除磁盘本身");
            using (var iter=Directory.EnumerateFileSystemEntries(path).GetEnumerator()) {
                if (iter.MoveNext()) throw new IOException("目录仍有内容或下级目录未删除");
            }
            NativeDirectory.RemoveEmpty(handle,(type & Kind.ReadOnly)!=0);
        }
        void Remove(Entry row) {
            string root=row.BasePath, prefix=Prefix(root);
            CheckAccess(Scope(row.Full));
            if(IsDrive(row.Full)) throw new IOException("不能删除磁盘本身");
            if(row.Full==root && row.Relative=="" && row.IsTarget && row.Id==identities[root]) {
                using(var locked=LockRoot(root,false,true)) DeleteVerified(row,locked.Type,locked.Handles.Last());
                return;
            }
            if (!row.Full.StartsWith(prefix,StringComparison.Ordinal) || row.Full.Length<=prefix.Length || row.Full != prefix+row.Relative) throw new IOException("路径超出扫描范围");
            string current=root;
            using (var g=LockRoot(root,false,false)) {
                Kind ancestors=g.Type & Inherited;
                foreach (string part in row.Relative.Split('\\')) {
                    ValidateName(part);
                    if (part.Length==0) throw new IOException("无效路径");
                    current=Path.Combine(current,part);
                    string id;
                    bool last = current==row.Full;
                    FileAttributes attr;
                    var handle=NativeDirectory.Open(current,last,out id,out attr);
                    g.Handles.Add(handle);
                    Kind currentType=Classify(Scope(current),attr); CheckAccess(currentType);
                    if (!last) {ancestors|=currentType & Inherited; continue;}
                    if(ancestors!=row.Ancestors) throw new IOException("上级目录属性已改变，请重新扫描");
                    if (id!=row.Id) throw new IOException("目录已被替换，请重新扫描");
                    DeleteVerified(row,currentType,handle);
                }
            }
        }
        public Dictionary<Entry,string> Clean(List<Entry> selection, CancellationToken token, Action<int> progress) {
            var results=new Dictionary<Entry,string>();
            var selected=new HashSet<Entry>(selection);
            foreach (var row in rows) {
                    if (token.IsCancellationRequested) break;
                    if (!row.Available || !row.Selected || !selected.Contains(row)) continue;
                    try { Remove(row); results.Add(row,null); }
                    catch (Exception e) { if (!Expected(e)) throw; results.Add(row,e.Message); }
                    progress(results.Count);
            }
            return results;
        }
    }
}
