using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Collections.Generic;
namespace ClearFolders {
    class Tests {
        static string work, root;
        static string Make(string relative) { return Directory.CreateDirectory(Path.Combine(root,relative)).FullName; }
        static void Check(bool ok, string title) { if(!ok) throw new Exception(title); Console.WriteLine("PASS " + title); }
        static void Main() {
            work=Path.GetFullPath(Path.Combine(Environment.CurrentDirectory,"test-"+Guid.NewGuid().ToString("N")));
            if(Directory.Exists(work)) throw new Exception();
            root=Path.Combine(work,"样本");
            Console.WriteLine("Test only in " + work);
            string leaf=Make(@"甲\乙\丙"), single=Make("单层"), file=Path.Combine(Make("保留"),"hidden.txt"),
                skip=Make(@".git\child"), hidden=Make("隐藏"), change=Make("稍后放文件"), other=Make(@"不勾选\子"), nested=Make(@"保留\可清空");
            File.WriteAllText(file,"keep"); File.SetAttributes(file,FileAttributes.Hidden);
            File.SetAttributes(hidden, File.GetAttributes(hidden)|FileAttributes.Hidden);
            var opt=new Options(); Action<int> progress=n=>{}; var token=CancellationToken.None;
            var shallow=new Cleaner(root,new Options{Recursive=false}).Scan(token,progress);
            Check(shallow.Count(x=>x.Selected)==2,"one level");
            var leaves=new Cleaner(root,new Options{Cascade=false}).Scan(token,progress);
            Check(leaves.Count(x=>x.Selected)==5,"leaves only");
            var test=new Cleaner(root,opt);
            var rows=test.Scan(token,progress);
            Check(rows.Count(x=>x.Selected)==8 && rows.Count(x=>x.Available)==11,"nested scan includes unselected types");
            var cancel=new CancellationTokenSource(); cancel.Cancel();
            Check(test.Clean(rows,cancel.Token,progress).Count==0,"cancel");
            File.WriteAllText(Path.Combine(change,"new.txt"),"new");
            var results=test.Clean(rows.Where(x=>x.Full!=other).ToList(),token,progress);
            foreach (var r in results) Console.WriteLine(r.Key.Relative + " => " + (r.Value??"deleted"));
            Check(results.Count(x=>x.Value==null)==5 && !Directory.Exists(leaf) && !Directory.Exists(single) && !Directory.Exists(nested) && !Directory.Exists(Path.Combine(root,"甲")),"bottom up removal");
            Check(Directory.Exists(skip) && Directory.Exists(other) && Directory.Exists(hidden) && Directory.Exists(root),"skipped, deselected, root");
            Check(File.ReadAllText(file)=="keep" && File.ReadAllText(Path.Combine(change,"new.txt"))=="new","hidden and new files");
            var second=new Cleaner(root,new Options{Types=Kind.Normal|Kind.Hidden});
            Check(second.Scan(token,progress).Any(x=>x.Full==hidden && x.Available),"hidden option");
            var empty=new Cleaner(single=Make("empty"),opt);
            Check(!empty.Scan(token,progress).Single().Selected && Directory.Exists(single),"empty root offered but not selected");
            opt.Last=root; opt.Exclusions="logs; temp"; string settings=Path.Combine(work,"settings.txt");
            Check(opt.Save(settings) && Options.Load(settings).Last==root && Options.Load(settings).Names().Contains("TEMP"),"preferences");
            opt.Remember=false; Check(opt.Save(settings) && Options.Load(settings).Last=="","forget path");
            var include=new Options{IncludeRoots=true};
            string a=Make("多选一"), b=Make(@"多选二"), child=Make(@"多选二\孩子"), occupied=Make("有内容"), absent=Path.Combine(root,"未找到");
            File.WriteAllText(Path.Combine(occupied,"零字节"),"");
            var inputs=string.Join(Environment.NewLine,child,a,b,absent,occupied, a+"\\",b.ToLowerInvariant());
            var batch=new Cleaner(inputs,include);
            var found=batch.Scan(token,progress);
            Check(batch.Roots.Count==5 && found.Count(x=>x.Available && x.IsTarget)==3 && found.Count(x=>!x.Available)==1,"dedup, overlapping targets and missing path");
            Check(batch.Clean(found,token,progress).Count(x=>x.Value==null)==3 && !Directory.Exists(a) && !Directory.Exists(b) && Directory.Exists(occupied),"batch empty and cascading roots");
            string parent=Make("保留根"), kid=Make(@"保留根\选中子"), inner=Make(@"保留根\选中子\内部");
            var keep=new Cleaner(kid+"\n"+parent,new Options());
            var keepRows=keep.Scan(token,progress);
            Check(keepRows.Count==3 && keepRows.Single(r=>r.Selected).Full==inner && keep.Clean(keepRows,token,progress).Count==1 && Directory.Exists(kid),"preserve nested targets");
            var chosen=new Cleaner(parent+"\n"+kid,include);
            var selected=chosen.Scan(token,progress);
            Check(chosen.Clean(selected.Where(r=>r.Full!=kid).ToList(),token,progress).All(r=>r.Value!=null) && Directory.Exists(kid),"deselection keeps parent");
            var changed=new Cleaner(single,include); var pending=changed.Scan(token,progress);
            File.WriteAllText(Path.Combine(single,"keep"),"keep");
            Check(changed.Clean(pending,token,progress).Single().Value!=null && Directory.Exists(single),"root rechecked");
            var stored=new Options{Last=inputs,IncludeRoots=true};
            Check(stored.Save(settings) && Options.Load(settings).Last==inputs && !Options.Load(settings).IncludeRoots,"multiple paths saved, root opt-in reset");
            string drive=Path.GetPathRoot(root);
            var whole=new Cleaner(drive,include);
            Check(whole.HasDrive && whole.Roots.Single()==drive,"drive recognized");
            var stop=new CancellationTokenSource();
            try {whole.Scan(stop.Token,n=>{stop.Cancel();stop.Token.ThrowIfCancellationRequested();});} catch(OperationCanceledException){}
            Check(stop.IsCancellationRequested,"drive root opened read-only, stopped before enumeration");
            if(!Categories.Administrator) {
                var system=new Cleaner(drive+"Windows",include);
                Check(!system.Scan(token,progress).Single().Available,"system excluded");
            }
            string types=Make("类型测试"), normal=Make(@"类型测试\普通"), h=Make(@"类型测试\隐藏"), ro=Make(@"类型测试\只读"), sys=Make(@"类型测试\系统"), both=Make(@"类型测试\组合"), reserve=Make(@"类型测试\.git\保留"), protectedDir=Make(@"类型测试\AppData\保护");
            File.SetAttributes(h,FileAttributes.Hidden); File.SetAttributes(ro,FileAttributes.ReadOnly);
            File.SetAttributes(sys,FileAttributes.System); File.SetAttributes(both,FileAttributes.System|FileAttributes.Hidden);
            string full=Make(@"类型测试\非空"); File.SetAttributes(full,FileAttributes.Hidden); File.WriteAllText(Path.Combine(full,"keep"),"x");
            var defaults=new Cleaner(types,new Options());
            var def=defaults.Scan(token,progress);
            Check(def.Single(x=>x.Selected).Full==normal && def.Any(x=>x.Full==both && x.Available && !x.Selected),"special types visible and off by default");
            File.SetAttributes(normal,FileAttributes.Hidden);
            Check(defaults.Clean(def,token,progress).Single().Value!=null && Directory.Exists(normal),"attribute change blocks removal");
            File.SetAttributes(normal,FileAttributes.Normal);
            foreach(var pair in new[]{new {Type=Kind.Hidden,Path=h},new {Type=Kind.System,Path=sys},new {Type=Kind.ReadOnly,Path=ro},new {Type=Kind.Reserved,Path=reserve},new {Type=Kind.Hidden|Kind.System,Path=both}}) {
                var filtered=new Cleaner(types,new Options{Types=pair.Type});
                var foundType=filtered.Scan(token,progress).Where(x=>x.Selected).ToList();
                Check(foundType.Count==(pair.Type==Kind.Reserved?2:1) && foundType.Any(x=>x.Full==pair.Path && x.Type==pair.Type),"filter "+pair.Type);
                var deleted=filtered.Clean(foundType,token,progress);
                foreach(var failed in deleted.Where(x=>x.Value!=null)) Console.WriteLine(failed.Value);
                Check(deleted.All(x=>x.Value==null) && !Directory.Exists(pair.Path) && Directory.Exists(normal) && Directory.Exists(protectedDir) && File.Exists(Path.Combine(full,"keep")),"remove "+pair.Type);
            }
            string shell=Make("只读容器"), childHidden=Make(@"只读容器\隐藏项");
            File.SetAttributes(shell,FileAttributes.ReadOnly); File.SetAttributes(childHidden,FileAttributes.Hidden);
            var traverse=new Cleaner(shell,new Options{Types=Kind.Hidden,IncludeRoots=true});
            var inside=traverse.Scan(token,progress);
            Check(inside.Single(x=>x.Selected).Full==childHidden && traverse.Clean(inside,token,progress).Single().Value==null && Directory.Exists(shell),"keep readonly container while removing hidden child");
            File.SetAttributes(shell,FileAttributes.Normal);
            string target=Make("后选"), leaf2=Make(@"后选\组合"), plain=Make(@"后选\常规"), under=Make(@"后选\上级\下级");
            File.SetAttributes(leaf2,FileAttributes.Hidden|FileAttributes.System);
            File.SetAttributes(Path.GetDirectoryName(under),FileAttributes.Hidden);
            var pick=new Options {Types=Kind.None}; var late=new Cleaner(target,pick);
            var preview=late.Scan(token,progress);
            Check(preview.Count==5 && preview.All(r=>!r.Selected && r.Available),"scan with no types checked");
            pick.Types=Kind.Normal; late.ApplyPreset(pick);
            Check(preview.Single(r=>r.Selected).Full==plain,"hidden descendants not preselected as ordinary");
            pick.Types|=Kind.Hidden; late.ApplyPreset(pick,Kind.Hidden);
            Check(preview.Count(r=>r.Selected)==3 && !preview.Single(r=>r.Full==leaf2).Selected,"post-scan partial attribute selection");
            pick.Types|=Kind.System; late.ApplyPreset(pick,Kind.System);
            Check(preview.Count(r=>r.Selected)==4,"post-scan combined types");
            pick.IncludeRoots=true; late.ApplyPreset(pick,Kind.None,true);
            Check(preview.All(r=>r.Selected),"post-scan root toggle");
            pick.Types=Kind.None; late.ApplyPreset(pick);
            var manual=preview.Single(r=>r.Full==leaf2); manual.Selected=true;
            Check(late.Clean(preview,token,progress).Single().Value==null && !Directory.Exists(leaf2) && Directory.Exists(plain),"individual exception with all types off");
            manual.Selected=false; manual.Done=true; manual.Available=false;
            pick.Types=Kind.Normal|Kind.Hidden; late.ApplyPreset(pick);
            Check(late.Clean(preview,token,progress).Count(x=>x.Value==null)==4 && !Directory.Exists(target),"second batch without rescan");
            if(!Categories.Administrator) {
                bool refused=false; try {new Cleaner(types,new Options{Types=Kind.Protected});} catch(UnauthorizedAccessException){refused=true;}
                Check(refused,"protected paths require admin");
            } else {
                var protectedTest=new Cleaner(types,new Options{Types=Kind.Protected}); var hits=protectedTest.Scan(token,progress);
                Check(protectedTest.Clean(hits,token,progress).Count(x=>x.Value==null)==2 && !Directory.Exists(protectedDir),"protected test tree");
            }
        }
    }
}
