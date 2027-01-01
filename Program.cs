using System.IO;
var root = Directory.CreateTempSubdirectory("mv-").FullName;
var src = Path.Combine(root, "src");
File.WriteAllText(src, "x");
var dir = Directory.CreateDirectory(Path.Combine(root, "dir")).FullName;
var fd = File.OpenHandle(dir, FileMode.Open, FileAccess.Read);
var targetPath = $"/proc/self/fd/{fd.DangerousGetHandle()}/name";
Directory.Delete(dir, recursive: true);
try { File.Move(src, targetPath, false); }
catch (Exception ex) { Console.WriteLine($"{ex.GetType().Name} hr={ex.HResult} msg={ex.Message}"); }
fd.Dispose();
// missing dir non-proc
File.WriteAllText(src, "x");
var target2 = Path.Combine(root, "missing", "name");
try { File.Move(src, target2, false); }
catch (Exception ex) { Console.WriteLine($"{ex.GetType().Name} hr={ex.HResult} msg={ex.Message}"); }
// into existing dir where target exists
var d2 = Directory.CreateDirectory(Path.Combine(root, "d2")).FullName;
File.WriteAllText(Path.Combine(d2, "f"), "y");
try { File.Move(src, Path.Combine(d2, "f"), false); }
catch (Exception ex) { Console.WriteLine($"{ex.GetType().Name} hr={ex.HResult} msg={ex.Message}"); }
// replace onto directory
var d3 = Directory.CreateDirectory(Path.Combine(d2, "sub")).FullName;
try { File.Move(src, d3, true); }
catch (Exception ex) { Console.WriteLine($"{ex.GetType().Name} hr={ex.HResult} msg={ex.Message}"); }
