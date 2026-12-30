# FulcrumFS.Benchmarks

Compares FulcrumFS v3 (the projects of this branch) with FulcrumFS 2.3 (the released NuGet packages) on the same machine and volume.

The program is built twice from the same source, once for each version. The v3 build has the `compare` command, which runs both builds alternately, one scenario
at a time and each in a process of its own, and writes one report.

## Building

From the root of the repository:

```
dotnet build Benchmarks/FulcrumFS.Benchmarks -c Release
dotnet build Benchmarks/FulcrumFS.Benchmarks -c Release -p:FulcrumFSBaseline=true
```

The executables are `bin/v3/Release/net10.0/FulcrumFS.Benchmarks` and `bin/v2/Release/net10.0/FulcrumFS.Benchmarks` in the directory of the project, with `.exe`
on Windows. The version of the packages is `FulcrumFSBaselineVersion` in the project file, and `-p:FulcrumFSBaselineVersion=<version>` uses another one.

## Trying it out

A quick pass takes about two minutes. It shows that everything works, and its numbers mean nothing.

```
cd Benchmarks/FulcrumFS.Benchmarks/bin
v3/Release/net10.0/FulcrumFS.Benchmarks compare --root <directory> --baseline v2/Release/net10.0/FulcrumFS.Benchmarks.exe --quick --repetitions 1
```

`--root` names the directory to work in, which decides the volume that is measured. It must be empty, not exist yet, or have been used by this program before; the
program refuses any other. It deletes only the `work` directory that it makes there, at the end of a run or, if a run was cut off, at the start of the next one.

## The full comparison

```
v3/Release/net10.0/FulcrumFS.Benchmarks compare --root <directory> --baseline v2/Release/net10.0/FulcrumFS.Benchmarks.exe --repetitions 2 --note "<the storage>"
```

This takes roughly an hour and needs 10 GB of free space. The program prints how much time is left after each scenario.

The machine has to be quiet for all of it: no builds, no tests, no large copies or downloads, no backup or virus scan, and nobody working on it. A laptop has to be
plugged in, and the machine must not go to sleep. Set up a virus scanner the way it is on the machines that matter, since it slows down every file that is created.

The report is written to `<root>/results/<time>`: `report.md` with the tables, and `results.json` with every measurement. It is updated after each scenario, so
Ctrl+C keeps what was measured until then.

- `--scenario <name>` runs only that scenario. It can be repeated, and takes a name (`add-small`) or a name with a number of concurrent callers (`add-small-c32`).
- `FulcrumFS.Benchmarks list` shows the scenarios of a build.
- `FulcrumFS.Benchmarks run --root <directory>` runs the scenarios with one build, without a report.

## Running it on a server

Publish both builds for the server, which then needs neither .NET nor the repository:

```
dotnet publish Benchmarks/FulcrumFS.Benchmarks -c Release -r linux-x64 --self-contained -o <output>/v3
dotnet publish Benchmarks/FulcrumFS.Benchmarks -c Release -r linux-x64 --self-contained -p:FulcrumFSBaseline=true -o <output>/v2
```

Use `win-x64` for a Windows server. Copy the whole `<output>` directory, about 170 MB, and run this in the copy:

```
chmod +x v3/FulcrumFS.Benchmarks v2/FulcrumFS.Benchmarks
v3/FulcrumFS.Benchmarks compare --root <directory on the volume to measure> --baseline v2/FulcrumFS.Benchmarks --repetitions 2 --note "<the storage>"
```

## Reading the report

- Both versions run with their default options, so the report compares what an application gets from each and not equal amounts of work. The options are listed in
  the report. v3 flushes more often than 2.3 when it adds a file and less often when it deletes one, and callers that commit at the same time share the flushes of
  its journal.
- In v3 an open also starts a session and rolls back what an ended process left unfinished. 2.3 leaves that to the next clean-up, so compare `recover-unfinished`
  before `open-unfinished`.
- Every operation that reads finds its files in the cache of the operating system.
- The repositories are new, so many operations also create the directories that a repository which has grown for a while has already.
- The peak working set covers the set-up of a scenario as well.
- A difference that is smaller than the one between the lowest and the highest rate of the same version says nothing.
