# Credits and third-party notices

Recursive Desktop doesn't bundle any third-party code or packages. It builds only on the .NET SDK and Windows itself. It does owe a debt to the projects below.

## MScholtes/VirtualDesktop

<https://github.com/MScholtes/VirtualDesktop> by Markus Scholtes, MIT License.

Windows has no public API for moving another program's window to a different virtual desktop. Markus Scholtes' VirtualDesktop project documents the undocumented Windows shell interfaces that make it possible, for each Windows release.

The interface definitions in `src/RecursiveDesktop.Core/Desktops/VirtualDesktopCom.cs` follow that project's work:
- interface IDs;
- method order;
- the `ImmersiveShell` / `IServiceProvider` approach.

They're reduced to the few methods Recursive Desktop calls. When a Windows update changes those interfaces, that repository is the place to look for the new definitions.

Recursive Desktop can also use that project's command-line tool (`VirtualDesktop11-24H2.exe` and its siblings) as a fallback backend, if you download it yourself and set `virtualDesktopCliPath`. It isn't included here.

## .NET and WPF

Built with [.NET](https://github.com/dotnet/runtime) and [WPF](https://github.com/dotnet/wpf) by Microsoft and the .NET Foundation, MIT License. The editor's dark and light looks come from WPF's built-in Fluent theme.

## Icons

The sidebar icons are glyphs from the Segoe Fluent Icons font, which ships with Windows 11. They're used through the font on your system, and no font files are included.

## Ninetails

[Ninetails](https://github.com/athenarw/ninetails) is a Firefox add-on by the same author. It labels Firefox windows as `[Name] …`, and Recursive Desktop recognises those labels when matching Firefox windows.
