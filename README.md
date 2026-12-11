# Tracciamento lavoro

Work-session tracker (WPF, .NET 10) driven by a Datalogic QW2500 barcode scanner.

- Current status, decisions and phase plan: [docs/STATUS-AND-PLAN.md](docs/STATUS-AND-PLAN.md)
- Scanner hardware findings: [docs/scanner-qw2500.md](docs/scanner-qw2500.md)
- Official scanner manual: [docs/manuals/QuickScan2500-PRG.pdf](docs/manuals/QuickScan2500-PRG.pdf)

## Building and shipping

- Develop: open the solution in Visual Studio (needs the .NET 10 SDK), F5 to run.
- Ship to a PC: right-click the project > Publish, or from a terminal:
  - `dotnet publish -p:PublishProfile=SelfContained` → `bin\Publish\self-contained` — copy this whole folder to the PC; nothing to install there (one big exe plus three native DLLs).
  - `dotnet publish -p:PublishProfile=FrameworkDependent` → `bin\Publish\framework-dependent` — small, but the PC needs the .NET 10 Desktop Runtime.
- The work log (`log.csv`) and settings (`settings.txt`, only after a manual port choice) live next to the exe. Keep a copy of `log.csv` before reinstalling anything.
