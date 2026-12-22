# Development instructions

## Pitfalls

- Keep the engine Native AOT: updates rename the running exe aside while AI sessions keep it running for hours, and a
  single-file .NET exe then crashes when it loads an assembly late (preloading the graph was tried in 1.3.x and did not
  suffice). `UpdateWhileRunningTests` proves it on the release build. The same holds for any Nexus C# product updated
  this way.
- The installation lives in the engine (`Installer.cs`, `SystemSetup.cs`); `install.ps1` only compiles from source when
  needed and starts `NexusFree.exe --install`. The elevated test of `SetupTests` registers a real task with its own
  name and folders: it runs on the (elevated) CI runners; locally, run the built test exe through `free`
  (`NexusFree.Tests.exe -class NexusFree.Tests.SetupTests -class NexusFree.Tests.AsUserTests`: `as_user` needs SYSTEM
  and a signed-in user, which the CI runners do not have), never against the installed NexusFree.
- Native AOT needs the C++ linker, found through `vswhere`: outside a developer prompt, add
  `%ProgramFiles(x86)%\Microsoft Visual Studio\Installer` to `PATH` (install.ps1, release.yml and the tests do).
