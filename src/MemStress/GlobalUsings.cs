// 隐式 using 不覆盖 WPF；这些命名空间每个 MainWindow 分片都要用，集中在这里，
// 各分片只保留自己特有的 using（审计 M1，2026-12-02：此前 12 个分片各自复制同一段）。
global using System.IO;
global using System.Collections.ObjectModel;
global using System.Collections.Concurrent;
global using System.Text.Json.Nodes;
global using MemStress.Core;
global using System.Windows;
global using System.Windows.Controls;
global using System.Windows.Media;
global using System.Windows.Threading;
