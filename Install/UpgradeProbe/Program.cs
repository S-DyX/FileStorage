using System;
using System.IO;
using System.Reflection;

// Load the installed package's actual journal implementation, including on 10.0.1.
// HTTP count uses the virtual file index and does not materialize a log snapshot.
const string root = "/var/bsa/filestorage/upgrade";
var assembly = Assembly.LoadFrom("/opt/bsa-filestorage/FileStorage.Core.dll");
var type = assembly.GetType("FileStorage.Core.Interfaces.FileStorageLog", true);
using (var log = (IDisposable)Activator.CreateInstance(type, root))
{
    if (type.GetMethod("GetLast").Invoke(log, null) == null)
        throw new InvalidDataException("Journal is empty");
}
if (!File.Exists(Path.Combine(root, "Log", "index.snapshot")))
    throw new InvalidDataException("No snapshot");
Console.WriteLine("Journal opened and snapshot present");
