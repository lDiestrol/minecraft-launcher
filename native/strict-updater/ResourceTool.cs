using Velopack.Packaging.Windows;
using Microsoft.Extensions.Logging.Abstractions;
var editor = new ResourceEdit(args[0], NullLogger.Instance);
editor.SetExeIcon(args[1]);
editor.Commit();
