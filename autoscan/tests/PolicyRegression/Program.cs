using Jellyfin.Plugin.AutoScan;

static void Check(bool condition, string message) {
    if (!condition) throw new InvalidOperationException(message);
}
var root=Path.Combine(Path.GetTempPath(),"autoscan-regression-"+Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try {
    var roots=PathSnapshot.ParseRoots(root+"; "+root+Path.DirectorySeparatorChar);
    Check(roots.Count==1,"Directory normalization failed");
    var extensions=PathSnapshot.ParseExtensions(".mkv; SRT");
    var path=Path.Combine(root,"movie.MKV");
    var initial=PathSnapshot.Read(roots,extensions,default);
    Check(initial.Count==0,"Initial folder should be empty");
    await File.WriteAllTextAsync(path,"first bytes");
    var added=PathSnapshot.Read(roots,extensions,default);
    Check(added.Count==1 && added.Contains(path),"New video not detected");
    await File.AppendAllTextAsync(path,"more bytes");
    File.SetLastWriteTimeUtc(path,DateTime.UtcNow.AddMinutes(-5));
    await File.WriteAllTextAsync(Path.Combine(root,"unrelated.txt"),"ignore");
    Check(added.SetEquals(PathSnapshot.Read(roots,extensions,default)),"Size or mtime changes must not cause refreshes");
    var moved=Path.Combine(root,"renamed.mkv");
    File.Move(path,moved);
    var renamed=PathSnapshot.Read(roots,extensions,default);
    Check(renamed.Except(added).Single()==moved && added.Except(renamed).Single()==path,"Rename must count as add and remove");
    File.Delete(moved);
    Check(PathSnapshot.Read(roots,extensions,default).Count==0,"Removal not detected");
    var gate=new PlaybackGate();
    Check(!gate.CanStart(true,TimeSpan.Zero),"Active playback must defer scan");
    Check(!gate.CanStart(false,TimeSpan.FromMinutes(1)),"Grace period must defer scan");
    Check(gate.CanStart(false,TimeSpan.Zero),"Idle playback with no grace must permit scan");
    Directory.Delete(root,true);
    try { PathSnapshot.Read(roots,extensions,default); throw new InvalidOperationException("Missing directory was treated as empty"); }
    catch(IOException) { }
    Console.WriteLine("PASS: path-only snapshots, add/remove/rename, extensions, missing directories and playback deferral");
} finally { if(Directory.Exists(root)) Directory.Delete(root,true); }
