using System;
using System.IO;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Specula.Setup;

internal static class PreflightChecks {
public static void Run() {
int count = 0;
void Require(bool condition, string name){if (!condition) throw new Exception(name); Console.WriteLine($"PASS {name}"); count++;}
const ushort x64=0x8664;
Require(Preflight.Supported(new Version(10,0,22000),x64,Architecture.X64,true),"win11-x64");
Require(!Preflight.Supported(new Version(10,0,19045),x64,Architecture.X64,true),"win10");
Require(!Preflight.Supported(new Version(10,0,26100),0xaa64,Architecture.X64,true),"ARM64-emulation");
Require(!Preflight.Supported(new Version(10,0,26100),x64,Architecture.X86,true),"x86-process");
Require(!Preflight.Supported(new Version(10,0,26100),x64,Architecture.X64,false),"server");
Require(!Preflight.PolicyBlocks(0,0,0,0),"ordinary");
Require(Preflight.PolicyBlocks(1,0,0,0),"unmanaged-blocked");
Require(Preflight.PolicyBlocks(2,0,0,0),"MSI-disabled");
Require(Preflight.PolicyBlocks(0,1,0,0),"per-user-blocked");
Require(Preflight.PolicyBlocks(0,0,1,1),"enforced-elevation");
Require(!Preflight.PolicyBlocks(0,0,0,1),"single-policy");
Require(Preflight.EnoughSpace(0,0),"uninstall-zero");
Require(Preflight.EnoughSpace(100,100),"exact-size");
Require(!Preflight.EnoughSpace(99,100),"low-disk");
Require(!Preflight.EnoughSpace(200,-1),"invalid-size");
var folder=@"D:\Профили\И 桜\AppData\Local";
Require(Preflight.SafeBase(folder,folder+@"\Programs\Specula-Partner"),"Unicode");
Require(!Preflight.SafeBase(folder, folder+@"\Programs\Other\..\Specula"),"parent-traversal");
Require(!Preflight.SafeBase(folder,folder+@"\Programs\Specula-Partner:ads"),"stream");
Require(!Preflight.SafeBase(folder,@"D:\Other\Programs\Specula-Partner"),"foreign-account");
Require(!Preflight.SafeBase(@"\\server\profile",@"\\server\profile\Programs\Specula-Partner"),"UNC");
Require(!Preflight.SafeBase(folder,folder+@"\Programs\Specula-Partner."),"trailing-dot");
Require(Preflight.TaskConflict("SPECULA.EXE","--tray"),"GUI-task");
Require(Preflight.TaskConflict("Specula.Cli.exe","collect"),"CLI-task");
Require(Preflight.TaskConflict("powershell.exe","Watch-SpeculaCollector.ps1"),"P5-task");
Require(!Preflight.TaskConflict("wscript.exe","Specula-Exchange"),"relay");
var fixture=Path.Combine(AppContext.BaseDirectory, "Синтетика "+Guid.NewGuid().ToString("N"));
var root=Path.Combine(fixture,"Specula-Partner");
var notes=new List<string>();
Require(!Preflight.PriorState(root,false,true,notes),"clean-state");
Directory.CreateDirectory(Path.Combine(root,"state"));
Directory.CreateDirectory(Path.Combine(root,"journal"));
var mark=Path.Combine(root,"state","node.json");
var testLock=Path.Combine(root,"journal","collector.lock");
File.WriteAllText(mark,"not a real node");
Require(Preflight.PriorState(root,false,true,notes),"portable-conflict");
Require(!Preflight.PriorState(root,true,false,notes),"managed-state");
Require(notes.Contains("Found · node") && notes.Contains("Обнаружено · узел"),"translated-details");
Require(File.ReadAllText(mark)=="not a real node","state-preserved");
using (File.Open(testLock,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None))
{
    bool refused=false;
    try{Preflight.PriorState(root,true,true,notes);}catch(IOException){refused=true;}
    Require(refused,"busy-lock");
}
Require(!Preflight.PriorState(root,true,true,notes),"released-lock");
File.WriteAllText(Path.Combine(root,"operations"),"folder collision");
Require(Preflight.PriorState(root,true,true,notes),"file-as-folder");
Require(Preflight.TreeWithoutLinks(root),"ordinary-tree");
Console.WriteLine($"TOTAL {count}");


}}
