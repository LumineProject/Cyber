using Cyber.Compiler;
using Cyber.Compiler.Lowering;
using Cyber.Compiler.Compilation;
using Cyber.Compiler.Project;
using Cyber.Compiler.Syntax;
using Lumine;

var failures = new List<string>();
Console.WriteLine("Cyber compiler regression suite");
var loadedCompiler = typeof(CyberLowCompilation).Assembly;
var loadedCompilerVersion = loadedCompiler.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
	.OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion;
Console.WriteLine($"Loaded compiler: {loadedCompilerVersion} ({loadedCompiler.Location})");
var localStorageOnly = args.Contains("--local-storage-only", StringComparer.Ordinal);
var cryptoLoweringOnly = args.Contains("--crypto-lowering-only", StringComparer.Ordinal);
var staticAliasesOnly = args.Contains("--static-aliases-only", StringComparer.Ordinal);
var stdlibContractsOnly = args.Contains("--stdlib-contracts-only", StringComparer.Ordinal);
var expressionTypesOnly = args.Contains("--expression-types-only", StringComparer.Ordinal);
Run("static aliases: closed generic aliases, nested overloads and out parameters", () => {
	var dir = Path.Combine(Path.GetTempPath(), "cyber-static-alias-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(dir);
	try {
		var file = Path.Combine(dir, "Aliases.cyberproj");
        File.WriteAllText(file, """
            {"root":"main.cyber","outputType":"exe","language":"freestanding","target":"lumine"}
            """);
        File.WriteAllText(Path.Combine(dir, "main.cyber"), """
            struct Box<T> {
                priv var value:T;
                new(value:T){this.value=value;}
                pub fn Get()->T{return this.value;}
                pub static fn Create(value:T)->Box<T>{return new Box<T>(value);}
                pub static fn Identity(value:T)->T{return value;}
            }
            type Box32=Box<u32>;
            type Box64=Box<u64>;
            type Alias32=Box32;
            fn pick(value:u32)->i32{return 32i32;}
            fn pick(value:u64)->i32{return 64i32;}
            fn assign(out value:Box32)->bool{value=Alias32.Create(42u32);return true;}
            fn main()->i32{
                var value=Box32.Create(0u32);
                if(!assign(out value)){return 1i32;}
                if(value.Get()!=42u32){return 2i32;}
                if(pick(Alias32.Identity(7u32))!=32i32){return 3i32;}
                if(pick(Box64.Identity(7u64))!=64i32){return 4i32;}
                return 0i32;
            }
            """);
		var built = CyberCompilation.Build(CyberProjectLoader.Load(file));
		Assert(built.Success && built.Assembly is not null, "static alias compilation failed: " +
			string.Join(Environment.NewLine, built.Diagnostics.Select(d => CyberDiagnosticFormatter.Format(d, includeSourceExcerpt: true))));
		using var vm = new LumineVm(built.Assembly!);
		Assert(vm.Run().AsI64() == 0, "static alias VM regression");
	}
	finally { Directory.Delete(dir, recursive: true); }
});

Run("static aliases: generic alias from CYLIB v1 and dependent package", () => {
	var dir = Path.Combine(Path.GetTempPath(), "cyber-static-alias-cylib-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(dir);
	var previousStdlib = Environment.GetEnvironmentVariable("CYBER_STDLIB");
	try {
		Environment.SetEnvironmentVariable("CYBER_STDLIB", dir);
		// PackSource uses the standard surface ABI (T[] = Array<T>) and
		// suppresses implicit imports for stdlib builds. Bootstrap the actual
		// dependency from source, never from the installed/stale v2 binaries.
		PackAliasFixtureStdlib(dir, "core");
		var provider = Path.Combine(dir, "alias_probe.cyber");
        File.WriteAllText(provider, """
            import "std/core";
            pub class Buffer<T> {
                priv var data:T[];
                new(data:T[]){this.data=data;}
                pub static fn Empty()->Buffer<T>{return new Buffer<T>(new T[0usize]);}
                pub static fn Create(length:usize)->Buffer<T>{return new Buffer<T>(new T[length]);}
                pub prop Length:usize => this.data.Length;
            }
            pub type ByteBuffer=Buffer<u8>;
            """);
		var providerPackage = Path.Combine(dir, "alias_probe.cylib");
		CyberLibraryPacker.PackSource("std/alias_probe", provider, providerPackage,
			version: CyberStandardLibrary.MinimumCompatibleModuleVersion);
		Assert(CyberCompiledLibrary.Load(providerPackage).Dependencies.Any(d => d.Module == "std/core"),
			"array-backed provider must record its std/core dependency");
		var dependent = Path.Combine(dir, "alias_consumer.cyber");
        File.WriteAllText(dependent, """
            import "std/alias_probe";
            pub fn assign(out value:ByteBuffer)->bool{value=ByteBuffer.Empty();return true;}
            pub fn test()->i32{
                var value=ByteBuffer.Create(1usize);
                if(value.Length!=1usize){return 3i32;}
                if(!assign(out value)){return 1i32;}
                if(value.Length!=0usize){return 2i32;}
                return 0i32;
            }
            """);
		var dependentPackage = Path.Combine(dir, "alias_consumer.cylib");
		CyberLibraryPacker.PackSource("std/alias_consumer", dependent, dependentPackage,
			version: CyberStandardLibrary.MinimumCompatibleModuleVersion);
		var loaded = CyberCompiledLibrary.Load(dependentPackage);
		Assert(loaded.Manifest.FormatVersion == 1 && loaded.HasPortableIr,
			"dependent package did not emit CYLIB v1 IRBC");
		var projectPath = Path.Combine(dir, "Consumer.cyberproj");
        File.WriteAllText(projectPath, """
            {"root":"consumer.cyber","outputType":"exe","language":"script","target":"lumine"}
            """);
        File.WriteAllText(Path.Combine(dir, "consumer.cyber"), """
            import "std/alias_consumer";
            fn main()->i32{return test();}
            """);
		// A user project targeting Lumine must use script, which shares the
		// standard surface ABI used by PackSource. Keep the fixture isolated:
		// only its explicit import and transitive CYLIB dependencies are loaded.
		var consumerProject = CyberProjectLoader.Load(projectPath);
		Assert(consumerProject.Language.Profile == CyberLanguageProfile.Script
			&& consumerProject.Target.Runtime == CyberRuntimeTarget.Lumine,
			"CYLIB alias consumer must use the script profile on LumineVM");
		Assert(consumerProject.Language.Arrays == CyberLanguageBindings.Standard.Arrays
			&& consumerProject.Language.ArrayType == CyberLanguageBindings.Standard.ArrayType
			&& consumerProject.Language.Strings == CyberLanguageBindings.Standard.Strings
			&& consumerProject.Language.StringType == CyberLanguageBindings.Standard.StringType,
			"CYLIB alias consumer must preserve the standard array and string ABI");
		var isolatedProject = consumerProject with { IsStandardLibraryBuild = true };
		Assert(CyberStandardLibrary.GetImplicitSources(isolatedProject).Count == 0,
			"CYLIB alias fixture must not load implicit stdlib modules");
		var built = CyberCompilation.Build(isolatedProject);
		Assert(built.Success && built.Assembly is not null, "CYLIB alias link failed: " +
			string.Join(Environment.NewLine, built.Diagnostics.Select(d => d.Message)));
		using var vm = new LumineVm(built.Assembly!);
		var exitCode = vm.Run().AsI64();
		Assert(exitCode == 0, $"CYLIB alias runtime regression: expected 0, got {exitCode}");
	}
	finally {
		Environment.SetEnvironmentVariable("CYBER_STDLIB", previousStdlib);
		Directory.Delete(dir, recursive: true);
	}
});

Run("static aliases: real std/environment CYLIB dependency chain", () => {
	var dir = Path.Combine(Path.GetTempPath(), "cyber-static-alias-environment-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(dir);
	var previousStdlib = Environment.GetEnvironmentVariable("CYBER_STDLIB");
	try {
		Environment.SetEnvironmentVariable("CYBER_STDLIB", dir);
		// Reproduce the exact production packaging boundary that failed before
		// hotfix 05. No installed packages, no host execution, no full stdlib.
		foreach (var module in new[] { "core", "system", "string", "environment" })
			PackAliasFixtureStdlib(dir, module);
		var environment = CyberCompiledLibrary.Load(Path.Combine(dir, "environment.cylib"));
		Assert(environment.Dependencies.Any(d => d.Module == "std/string"),
			"std/environment did not record its string dependency");
		Assert(environment.LoadPortableIr()!.Functions.Any(fn =>
			fn.DebugInfo?.DisplayName == "Environment.GetVariable"),
			"std/environment.GetVariable has no verified IR body");
	}
	finally {
		Environment.SetEnvironmentVariable("CYBER_STDLIB", previousStdlib);
		Directory.Delete(dir, recursive: true);
	}
});

Run("stdlib contracts: UTF-8 scalar boundaries and out assignment", () =>
	RunStdlibContractFixture("Utf8Out", ["core", "system", "string", "text"]));
Run("stdlib contracts: VarInt and ZigZag target widths", () =>
	RunStdlibContractFixture("SerializationWidths", ["core", "system", "serialization"]));

Run("expression types: fields, properties, arithmetic and conditional overloads", () => {
	var dir = Path.Combine(Path.GetTempPath(), "cyber-expression-overloads-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(dir);
	try {
		var file = Path.Combine(dir, "Expressions.cyberproj");
        File.WriteAllText(file, """
            {"root":"main.cyber","outputType":"exe","language":"freestanding","target":"lumine"}
            """);
        File.WriteAllText(Path.Combine(dir, "main.cyber"), """
            var evaluations:i32=0i32;
            fn pick(value:u8)->i32{return 8i32;}
            fn pick(value:u32)->i32{return 32i32;}
            fn pick(value:u64)->i32{return 64i32;}
            fn pick(value:f32)->i32{return 132i32;}
            fn pick(value:f64)->i32{return 164i32;}
            fn byteValue(value:u8)->u8{evaluations+=1i32;return value;}
            struct Probe {
                priv var word:u64;
                new(word:u64){this.word=word;}
                pub prop Word:u64=>this.word;
                pub fn Check()->i32{return pick(this.word * 5u64);}
                pub fn Choose(value:u8)->i32{return value as i32;}
                pub fn Choose(value:u64)->i32{return 64i32;}
            }
            fn main()->i32{
                var probe=new Probe(3u64);
                if(probe.Check()!=64i32){return 1i32;}
                if(pick(probe.Word)!=64i32){return 2i32;}
                if(pick(2.0f64*2.0f64+3.0f64*3.0f64)!=164i32){return 3i32;}
                if(pick(2.0f32*2.0f32)!=132i32){return 4i32;}
                if(probe.Choose((2u8<<4u8)|1u8)!=33i32){return 5i32;}
                var flag=true;
                if(probe.Choose(flag?byteValue(7u8):byteValue(9u8))!=7i32){return 6i32;}
                flag=false;
                if(probe.Choose(flag?byteValue(7u8):byteValue(9u8))!=9i32){return 7i32;}
                if(evaluations!=2i32){return 8i32;}
                if(pick(4u64+2)!=64i32){return 9i32;}
                return 0i32;
            }
            """);
		var built = CyberCompilation.Build(CyberProjectLoader.Load(file));
		Assert(built.Success && built.Assembly is not null, "expression overload compilation failed: " +
			string.Join(Environment.NewLine, built.Diagnostics.Select(d => CyberDiagnosticFormatter.Format(d, includeSourceExcerpt: true))));
		using var vm = new LumineVm(built.Assembly!);
		var result = vm.Run().AsI64();
		Assert(result == 0, $"expression overload runtime regression: case {result}");
	}
	finally { Directory.Delete(dir, recursive: true); }
});

Run("expression types: contextual literals and incompatible numeric widths", () => {
	var dir = Path.Combine(Path.GetTempPath(), "cyber-expression-overloads-negative-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(dir);
	try {
		var file = Path.Combine(dir, "Expressions.cyberproj");
        File.WriteAllText(file, """
            {"root":"main.cyber","outputType":"exe","language":"freestanding","target":"lumine"}
            """);
		var source = Path.Combine(dir, "main.cyber");
        File.WriteAllText(source, """
            fn pick(value:u32)->i32{return 32i32;}
            fn pick(value:u64)->i32{return 64i32;}
            fn main()->i32{return pick(1+2);}
            """);
		var contextual = CyberLowCompilation.Build(CyberProjectLoader.Load(file));
		Assert(!contextual.Success && contextual.Diagnostics.Any(d => d.Message.Contains("ambiguous", StringComparison.Ordinal)),
			"contextual literal expression was prematurely assigned a width");
        File.WriteAllText(source, """
            fn pick(value:u32)->i32{return 32i32;}
            fn pick(value:u64)->i32{return 64i32;}
            fn main()->i32{return pick(1u8+2u8);}
            """);
		var incompatible = CyberLowCompilation.Build(CyberProjectLoader.Load(file));
		Assert(!incompatible.Success && incompatible.Diagnostics.Any(d => d.Message.Contains("No overload", StringComparison.Ordinal)),
			"typed u8 arithmetic was implicitly widened during overload resolution");
	}
	finally { Directory.Delete(dir, recursive: true); }
});

Run("expression types: real JSON, math, random, URI and numerics CYLIBs", () => {
	var dir = Path.Combine(Path.GetTempPath(), "cyber-expression-stdlib-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(dir);
	var previousStdlib = Environment.GetEnvironmentVariable("CYBER_STDLIB");
	try {
		Environment.SetEnvironmentVariable("CYBER_STDLIB", dir);
		// Explicit topological order; no installed binary fallback.
		foreach (var module in new[] { "core", "system", "bits", "string", "text", "collections", "json", "math", "random", "uri", "numerics" })
			PackAliasFixtureStdlib(dir, module);
	}
	finally {
		Environment.SetEnvironmentVariable("CYBER_STDLIB", previousStdlib);
		Directory.Delete(dir, recursive: true);
	}
});

Run("local storage: conditional ref/in/out, address aliases, and loop back edges", () => {
	var dir = Path.Combine(Path.GetTempPath(), "cyber-local-storage-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(dir);
	try {
		var file = Path.Combine(dir, "Storage.cyberproj");
        File.WriteAllText(file, """
            {"root":"main.cyber","outputType":"exe","language":"freestanding","target":"lumine"}
            """);
        File.WriteAllText(Path.Combine(dir, "main.cyber"), """
            fn bump(ref value:i32)->void { unchecked { value+=1i32; } }
            fn read(in value:i32)->i32 { return value; }
            fn assignOut(out value:i32)->void { value=20i32; }
            fn branch(flag:bool, seed:i32)->i32 {
                var value=seed;
                if(flag){bump(ref value);}else{value=30i32;}
                return value;
            }
            fn parameter(flag:bool, value:i32, extra:i32)->i32 {
                if(flag){bump(ref value);}
                unchecked { return value+extra; }
            }
            fn optionalOut(flag:bool)->i32 {
                var value:i32=7i32;
                if(flag){assignOut(out value);}
                return value;
            }
            fn bothOut(flag:bool)->i32 {
                var value:i32;
                if(flag){assignOut(out value);}else{value=8i32;}
                return value;
            }
            fn repeatUntil(count:i32)->i32 {
                var value:i32=0i32;
                while(value<count){bump(ref value);}
                return value;
            }
            fn range()->i32 {
                var total:i32=0i32;
                for(var i in 0i32 .. 5i32){
                    if(i==1i32){bump(ref i);}
                    unchecked { total+=i; }
                }
                return total;
            }
            fn alias(flag:bool)->i32 {
                var value:i32=11i32;
                if(flag){var aliasValue:i32& = &value; aliasValue=19i32;}
                return value;
            }
            fn shortCircuit(flag:bool)->i32 {
                var value:i32=4i32;
                if(flag && read(in value)==4i32){value=9i32;}
                return value;
            }
            fn plain()->i32 { var value:i32=9i32; return value; }
            fn main()->i32 {
                if(branch(true,10i32)!=11i32){return 1i32;}
                if(branch(false,10i32)!=30i32){return 2i32;}
                if(parameter(false,3i32,9i32)!=12i32){return 3i32;}
                if(parameter(true,3i32,9i32)!=13i32){return 4i32;}
                if(optionalOut(false)!=7i32||optionalOut(true)!=20i32){return 5i32;}
                if(bothOut(false)!=8i32||bothOut(true)!=20i32){return 6i32;}
                if(repeatUntil(0i32)!=0i32||repeatUntil(5i32)!=5i32){return 7i32;}
                if(range()!=9i32){return 8i32;}
                if(alias(false)!=11i32||alias(true)!=19i32){return 9i32;}
                if(shortCircuit(false)!=4i32||shortCircuit(true)!=9i32){return 10i32;}
                return 0i32;
            }
            """);
		var project = CyberProjectLoader.Load(file);
		var low = CyberLowCompilation.Build(project);
		Assert(low.Success && low.Module is not null,
			"address-taken locals failed Low IR verification: " + string.Join("; ", low.Diagnostics.Select(d => d.Message)));
		var plain = low.Module!.Functions.Single(fn => fn.DebugInfo?.DisplayName == "plain");
		Assert(!plain.Code.Any(ins => ins.Op == CyberLowOp.StackAlloc), "ordinary local unexpectedly spilled to memory");
		var built = CyberCompilation.Build(project);
		Assert(built.Success && built.Assembly is not null,
			"address-taken locals failed bytecode emission: " + string.Join("; ", built.Diagnostics.Select(d => d.Message)));
		using var vm = new LumineVm(built.Assembly!);
		var result = vm.Run().AsI64();
		Assert(result == 0, $"address-taken local runtime regression: main returned {result}");
	}
	finally { Directory.Delete(dir, recursive: true); }
});

Run("local storage: an out slot does not imply definite assignment", () => {
	var dir = Path.Combine(Path.GetTempPath(), "cyber-local-storage-unassigned-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(dir);
	try {
		var file = Path.Combine(dir, "Storage.cyberproj");
        File.WriteAllText(file, """
            {"root":"main.cyber","outputType":"exe","language":"freestanding","target":"lumine"}
            """);
        File.WriteAllText(Path.Combine(dir, "main.cyber"), """
            fn assignOut(out value:i32)->void { value=20i32; }
            fn probe(flag:bool)->i32 { var value:i32; if(flag){assignOut(out value);} return value; }
            fn main()->i32 { return probe(false); }
            """);
		var low = CyberLowCompilation.Build(CyberProjectLoader.Load(file));
		Assert(!low.Success && low.Diagnostics.Any(d => d.Message.Contains("definitely assigned", StringComparison.Ordinal)),
			"reserved address slot incorrectly made an uninitialized local readable");
	}
	finally { Directory.Delete(dir, recursive: true); }
});

Run("Lumine MemSet fills allocated bytes and rejects out-of-bounds writes", () => {
	var memory = new LumineMemory();
	var ptr = memory.Alloc(8);
	memory.Fill(ptr, 0xa5, 8);
	Assert(memory.ReadBytes(ptr, 8).SequenceEqual(Enumerable.Repeat((byte)0xa5, 8)),
		"MemSet did not fill the requested bytes");
	memory.Fill(ptr + 2, 0, 3);
	Assert(memory.ReadBytes(ptr, 8).SequenceEqual(new byte[] { 0xa5, 0xa5, 0, 0, 0, 0xa5, 0xa5, 0xa5 }),
		"MemSet modified bytes outside the requested span");
	var rejected = false;
	try { memory.Fill(ptr + 6, 0, 4); }
	catch (LumineTrap) { rejected = true; }
	Assert(rejected, "MemSet accepted an out-of-bounds write");
	memory.Free(ptr);
	rejected = false;
	try { memory.Fill(ptr, 1, 1); }
	catch (LumineTrap) { rejected = true; }
	Assert(rejected, "MemSet accepted a write after free");
});

Run("compound indexed assignment updates storage and evaluates its index once", () => {
	var dir = Path.Combine(Path.GetTempPath(), "cyber-index-compound-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(dir);
	try {
		var file = Path.Combine(dir, "Indexed.cyberproj");
        File.WriteAllText(file, """
            {"root":"main.cyber","outputType":"exe","language":"freestanding","target":"lumine"}
            """);
        File.WriteAllText(Path.Combine(dir, "main.cyber"), """
            var indexCalls: i32 = 0i32;
            fn NextIndex() -> usize {
                unchecked { indexCalls += 1i32; }
                return 0usize;
            }
            fn main() -> i32 {
                var data = new u8[2usize];
                data[0usize] = 1u8;
                data[NextIndex()] |= 2u8;
                data[0usize] ^= 1u8;
                data[0usize] <<= 1u8;
                unchecked { return (data[0usize] as i32) * 10i32 + indexCalls; }
            }
            """);
		var project = CyberProjectLoader.Load(file);
		var low = CyberLowCompilation.Build(project);
		Assert(low.Success && low.Module is not null,
			"compound indexed assignment failed to lower: " +
			string.Join("; ", low.Diagnostics.Select(d => d.Message)));
		var built = CyberCompilation.Build(project);
		Assert(built.Success && built.Assembly is not null,
			"compound indexed assignment failed to emit: " +
			string.Join("; ", built.Diagnostics.Select(d => d.Message)));
		using var vm = new LumineVm(built.Assembly!);
		Assert(vm.Run().AsI64() == 41,
			"compound indexer did not store its result or evaluated the index more than once");
	}
	finally { Directory.Delete(dir, recursive: true); }
});

Run("compound indexed assignment uses writable ref-return indexers like Span", () => {
	var dir = Path.Combine(Path.GetTempPath(), "cyber-span-compound-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(dir);
	try {
		var file = Path.Combine(dir, "Span.cyberproj");
        File.WriteAllText(file, """
            {"root":"main.cyber","outputType":"exe","language":"freestanding","target":"lumine"}
            """);
        File.WriteAllText(Path.Combine(dir, "main.cyber"), """
            readonly struct TinySpan {
                priv var data: u8[];
                new(data: u8[]) { this.data = data; }
                pub oper [](index: usize) -> u8& { return &this.data[index]; }
            }
            fn main() -> i32 {
                var storage = new u8[1usize];
                storage[0usize] = 1u8;
                var span = new TinySpan(storage);
                span[0usize] |= 6u8;
                return storage[0usize] as i32;
            }
            """);
		var project = CyberProjectLoader.Load(file);
		var compiled = CyberCompilation.Build(project);
		Assert(compiled.Success && compiled.Assembly is not null,
			"ref-return indexer compound assignment failed: " +
			string.Join("; ", compiled.Diagnostics.Select(d => d.Message)));
		using var vm = new LumineVm(compiled.Assembly!);
		Assert(vm.Run().AsI64() == 7,
			"compound assignment through a ref-return indexer failed to mutate backing storage");
	}
	finally { Directory.Delete(dir, recursive: true); }
});

Run("compound indexed assignment rejects bitwise operations on float elements", () => {
	var dir = Path.Combine(Path.GetTempPath(), "cyber-index-compound-invalid-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(dir);
	try {
		var file = Path.Combine(dir, "Indexed.cyberproj");
        File.WriteAllText(file, """
            {"root":"main.cyber","outputType":"exe","language":"freestanding","target":"lumine"}
            """);
        File.WriteAllText(Path.Combine(dir, "main.cyber"), """
            fn main() -> i32 {
                var data = new f32[1usize];
                data[0usize] |= 2f32;
                return 0i32;
            }
            """);
		var low = CyberLowCompilation.Build(CyberProjectLoader.Load(file));
		Assert(!low.Success && low.Diagnostics.Any(d =>
				d.Message.Contains("requires integer indexed elements", StringComparison.Ordinal)),
			"bitwise assignment accepted floating-point indexed storage");
	}
	finally { Directory.Delete(dir, recursive: true); }
});

Run("CYLIB v1 compiles concrete bodies and retains generic templates only", () => {
	var root = Path.Combine(Path.GetTempPath(), "cyber-cylib-v1-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(root);
	var originalRoot = Environment.GetEnvironmentVariable("CYBER_STDLIB");
	try {
		var sourcePath = Path.Combine(root, "verified_probe.cyber");
		var destination = Path.Combine(root, "verified_probe.cylib");
        File.WriteAllText(sourcePath, """
            pub fn double(value: i32) -> i32 { return value + value; }
            pub fn identity<T>(value: T) -> T { return value; }
            """);
		Environment.SetEnvironmentVariable("CYBER_STDLIB", root);
		CyberLibraryPacker.PackSource("std/verified_probe", sourcePath, destination,
			version: CyberStandardLibrary.MinimumCompatibleModuleVersion);
		var bytes = File.ReadAllBytes(destination);
		Assert(bytes[4] == 1 && bytes[5] == 0, "CYLIB public header must use v1");
		var obsolete = Path.Combine(root, "obsolete.cylib");
		bytes[4] = 3;
		File.WriteAllBytes(obsolete, bytes);
		var obsoleteRejected = false;
		try {
			_ = CyberCompiledLibrary.Load(obsolete);
		} catch (InvalidDataException) {
			obsoleteRejected = true;
		}
		Assert(obsoleteRejected, "pre-public CYLIB v3 must be rejected");
		File.Delete(obsolete);
		var package = CyberCompiledLibrary.Load(destination);
		Assert(package.Manifest.FormatVersion == 1 && package.HasPortableIr && package.HasEmbeddedSource,
			"CYLIB v1 package is missing IRBC or generic template declarations");
		Assert(package.Manifest.ImplementationKind == "portable-ir-templates",
			"CYLIB v1 was packaged as source-only");
		var template = package.LoadEmbeddedSource()!;
		Assert(!template.Contains("value + value", StringComparison.Ordinal),
			"concrete implementation leaked into the source projection");
		Assert(template.Contains("return value;", StringComparison.Ordinal),
			"generic body was lost during projection");
		var ir = package.LoadPortableIr();
		Assert(ir is not null && ir.Functions.Any(fn =>
				fn.DebugInfo?.DisplayName == "double"),
			"compiled concrete function is absent from IRBC");
		var projectPath = Path.Combine(root, "Consumer.cyberproj");
        File.WriteAllText(projectPath, """
            {"root":"consumer.cyber","outputType":"exe","language":"freestanding","target":"lumine"}
            """);
        File.WriteAllText(Path.Combine(root, "consumer.cyber"), """
            import "std/verified_probe";
            fn main() -> i32 { return double(5); }
            """);
		var project = CyberProjectLoader.Load(projectPath) with { IsStandardLibraryBuild = true };
		var compiled = CyberLowCompilation.Build(project);
		Assert(compiled.Success, "CYLIB v1 IR import failed: " +
			string.Join("; ", compiled.Diagnostics.Select(d => d.Message)));
	}
	finally {
		Environment.SetEnvironmentVariable("CYBER_STDLIB", originalRoot);
		Directory.Delete(root, recursive: true);
	}
});

Run("CYLIB v1 links overloads with identical Low ABI by semantic signature", () => {
	// Both overloads are (Ptr) -> I32 in Low IR, just like
	// BinaryPrimitives.Require(Span<u8>) and Require(ReadOnlySpan<u8>).
	var root = Path.Combine(Path.GetTempPath(), "cyber-cylib-ir-overloads-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(root);
	var previousStdlib = Environment.GetEnvironmentVariable("CYBER_STDLIB");
	try {
		Environment.SetEnvironmentVariable("CYBER_STDLIB", root);
		var provider = Path.Combine(root, "overload_probe.cyber");
        File.WriteAllText(provider, """
            pub struct Dispatch {
                pub static fn Require(value: u8*) -> i32 { return 11; }
                pub static fn Require(value: i32*) -> i32 { return 22; }
                pub static fn Read8(value: u8*) -> i32 { return Dispatch.Require(value); }
                pub static fn Read32(value: i32*) -> i32 { return Dispatch.Require(value); }
            }
            """);
		var providerPackage = Path.Combine(root, "overload_probe.cylib");
		CyberLibraryPacker.PackSource("std/overload_probe", provider, providerPackage,
			version: CyberStandardLibrary.MinimumCompatibleModuleVersion);
		var packaged = CyberCompiledLibrary.Load(providerPackage);
		var functions = packaged.LoadPortableIr()!.Functions
			.Where(fn => fn.DebugInfo?.DisplayName == "Dispatch.Require").ToArray();
		Assert(functions.Length == 2, "both typed Require overloads must be packaged");
		Assert(functions.All(fn => fn.ParameterTypes.SequenceEqual(new[] { CyberLowType.Ptr })),
			"test does not reproduce the identical-Low-ABI overload collision");
		Assert(functions.Select(fn => fn.DebugInfo!.OverloadKey).Distinct().Count() == 2,
			"IRBC must preserve distinct high-level parameter types");

		// Importing the first package while compiling a dependent package must
		// bind each declaration to its exact IR body, not to the first Ptr match.
		var dependent = Path.Combine(root, "dependent_probe.cyber");
        File.WriteAllText(dependent, """
            import "std/overload_probe";
            pub fn test(a: u8*, b: i32*) -> i32 {
                return Dispatch.Read8(a) + Dispatch.Read32(b);
            }
            """);
		var dependentPackage = Path.Combine(root, "dependent_probe.cylib");
		CyberLibraryPacker.PackSource("std/dependent_probe", dependent, dependentPackage,
			version: CyberStandardLibrary.MinimumCompatibleModuleVersion);
		var loaded = CyberCompiledLibrary.Load(dependentPackage);
		Assert(loaded.HasPortableIr && loaded.LoadPortableIr()!.Functions.Any(fn =>
				fn.DebugInfo?.DisplayName == "test"),
			"dependent package failed to link imported semantic overloads");
	}
	finally {
		Environment.SetEnvironmentVariable("CYBER_STDLIB", previousStdlib);
		Directory.Delete(root, recursive: true);
	}
});

Run("CYLIB v1 never ships a source file that fails semantic compilation", () => {
	var root = Path.Combine(Path.GetTempPath(), "cyber-cylib-reject-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(root);
	var originalRoot = Environment.GetEnvironmentVariable("CYBER_STDLIB");
	try {
		Environment.SetEnvironmentVariable("CYBER_STDLIB", root);
		var source = Path.Combine(root, "broken.cyber");
		var destination = Path.Combine(root, "broken.cylib");
		File.WriteAllText(source, "pub fn broken() -> i32 { return noSuchSymbol; }");
		var rejected = false;
		try { CyberLibraryPacker.PackSource("std/broken", source, destination); }
		catch (InvalidDataException) { rejected = true; }
		Assert(rejected, "invalid source was accepted by CYLIB packer");
		Assert(!File.Exists(destination), "failed CYLIB build wrote a distributable package");
	}
	finally {
		Environment.SetEnvironmentVariable("CYBER_STDLIB", originalRoot);
		Directory.Delete(root, recursive: true);
	}
});

Run("crypto lowering: indexed values select exact overloads without duplicate evaluation", () => {
	var dir = Path.Combine(Path.GetTempPath(), "cyber-indexed-overloads-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(dir);
	try {
		var file = Path.Combine(dir, "Indexed.cyberproj");
        File.WriteAllText(file, """
            {"root":"main.cyber","outputType":"exe","language":"freestanding","target":"lumine"}
            """);
        File.WriteAllText(Path.Combine(dir, "main.cyber"), """
            var indexCalls:i32=0i32;
            fn nextIndex()->usize { unchecked { indexCalls+=1i32; } return 0usize; }
            fn nextCount()->u32 { if(indexCalls!=1i32){return 1u32;} unchecked {indexCalls+=1i32;} return 16u32; }
            struct Bits {
                pub static fn RotateLeft(value:u32,count:u32)->u32 {
                    return (value<<count)|(value>>(32u32-count));
                }
                pub static fn RotateLeft(value:u64,count:u32)->u64 {
                    return (value<<(count as u64))|(value>>((64u32-count) as u64));
                }
            }
            readonly struct TinySpan {
                priv var data:u32[];
                new(data:u32[]) { this.data=data; }
                pub oper [](index:usize)->u32& { return &this.data[index]; }
            }
            fn rotate(state:u32*)->u32 {
                unsafe { state[0usize]=Bits.RotateLeft(state[nextIndex()],nextCount()); return state[0usize]; }
            }
            fn main()->i32 {
                var state=stackalloc<u32>(1usize);
                unsafe { state[0usize]=0x12345678u32; }
                if(rotate(state)!=0x56781234u32){return 1i32;}
                if(indexCalls!=2i32){return 2i32;}
                unsafe { if(Bits.RotateLeft(state[0usize],16u32)!=0x12345678u32){return 6i32;} }
                var array=new u64[1usize]; array[0usize]=0x0123456789ABCDEFu64;
                if(Bits.RotateLeft(array[0usize],8u32)!=0x23456789ABCDEF01u64){return 3i32;}
                var storage=new u32[1usize]; storage[0usize]=0x12345678u32;
                var span=new TinySpan(storage);
                if(Bits.RotateLeft(span[0usize],8u32)!=0x34567812u32){return 4i32;}
                if(Bits.RotateLeft((storage[0usize]),(8))!=0x34567812u32){return 5i32;}
                return 0i32;
            }
            """);
		var built = CyberCompilation.Build(CyberProjectLoader.Load(file));
		Assert(built.Success && built.Assembly is not null,
			"indexed overload resolution failed:" + Environment.NewLine + string.Join(Environment.NewLine,
				built.Diagnostics.Select(d => CyberDiagnosticFormatter.Format(d, includeSourceExcerpt: true))));
		using var vm = new LumineVm(built.Assembly!);
		var result = vm.Run().AsI64();
		Assert(result == 0, $"indexed overload runtime regression: main returned {result}");
	}
	finally { Directory.Delete(dir, recursive: true); }
});

Run("crypto lowering: incompatible indexed argument types cannot select an overload", () => {
	var dir = Path.Combine(Path.GetTempPath(), "cyber-indexed-overloads-reject-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(dir);
	try {
		var file = Path.Combine(dir, "Reject.cyberproj");
        File.WriteAllText(file, """
            {"root":"main.cyber","outputType":"exe","language":"freestanding","target":"lumine"}
            """);
        File.WriteAllText(Path.Combine(dir, "main.cyber"), """
            fn pick(a:u32,b:u32)->i32 { return 1i32; }
            fn pick(a:u64,b:u64)->i32 { return 2i32; }
            fn main()->i32 {
                var a=new u32[1usize]; var b=new u64[1usize];
                return pick(a[0usize],b[0usize]);
            }
            """);
		var built = CyberCompilation.Build(CyberProjectLoader.Load(file));
		Assert(!built.Success && built.Diagnostics.Any(d =>
			d.Message.Contains("No overload of 'pick'", StringComparison.Ordinal)
			&& d.Message.Contains("Bound argument types:", StringComparison.Ordinal)),
			"incompatible indexed arguments were accepted or failed for an unrelated reason: "
			+ string.Join("; ", built.Diagnostics.Select(d => d.Message)));
	}
	finally { Directory.Delete(dir, recursive: true); }
});

Run("crypto lowering: explicit byte extraction and target-width shift counts", () => {
	var dir = Path.Combine(Path.GetTempPath(), "cyber-crypto-casts-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(dir);
	try {
		var file = Path.Combine(dir, "Casts.cyberproj");
        File.WriteAllText(file, """
            {"root":"main.cyber","outputType":"exe","language":"freestanding","target":"lumine"}
            """);
        File.WriteAllText(Path.Combine(dir, "main.cyber"), """
            fn byteAt(value:u64,i:usize)->u8 {
                return (value>>(((7usize-i) as u64)*8u64)) as~ u8;
            }
            fn main()->i32 {
                var value:u64=0xFEDCBA9876543210u64;
                if(byteAt(value,0usize)!=0xFEu8){return 1i32;}
                if(byteAt(value,4usize)!=0x76u8){return 2i32;}
                if(byteAt(value,7usize)!=0x10u8){return 3i32;}
                if((value as~ u32)!=0x76543210u32){return 4i32;}
                return 0i32;
            }
            """);
		var built = CyberCompilation.Build(CyberProjectLoader.Load(file));
		Assert(built.Success && built.Assembly is not null,
			"crypto cast lowering failed: " + string.Join("; ", built.Diagnostics.Select(d => d.Message)));
		Assert(!built.Diagnostics.Any(d => d.Code == "CY2102"), "explicit truncation unexpectedly emitted CY2102");
		using var vm = new LumineVm(built.Assembly!);
		var result = vm.Run().AsI64();
		Assert(result == 0, $"crypto byte extraction runtime regression: main returned {result}");
	}
	finally { Directory.Delete(dir, recursive: true); }
});

Run("nested static call return types select exact numeric overloads", () => {
	// Regression for std/io's ByteSwap(ReadUIntXXLittleEndian(...)) calls.
	// Before the fix, the nested Type.Method(...) result was inferred as
	// unknown, giving all three ByteSwap overloads the same score.
	var root = Path.Combine(Path.GetTempPath(), "cyber-nested-static-overloads-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(root);
	try {
		var projectFile = Path.Combine(root, "NestedStatic.cyberproj");
		File.WriteAllText(projectFile,
			"{\"name\":\"NestedStatic\",\"root\":\"main.cyber\",\"outputType\":\"exe\",\"language\":\"freestanding\",\"target\":\"lumine\"}");
        File.WriteAllText(Path.Combine(root, "main.cyber"), """
            struct Reader {
                pub static fn Read16() -> u16 { return 10u16; }
                pub static fn Read32() -> u32 { return 20u32; }
                pub static fn Read64() -> u64 { return 30u64; }
            }
            struct Bits {
                pub static fn Swap(value: u16) -> u16 { return value; }
                pub static fn Swap(value: u32) -> u32 { return value; }
                pub static fn Swap(value: u64) -> u64 { return value; }
            }
            fn main() -> i32 {
                var small: u16 = Bits.Swap(Reader.Read16());
                var medium: u32 = Bits.Swap(Reader.Read32());
                var large: u64 = Bits.Swap(Reader.Read64());
                return small as i32;
            }
            """);
		var compiled = CyberLowCompilation.Build(CyberProjectLoader.Load(projectFile));
		Assert(compiled.Success, "nested static overload resolution failed: " +
			string.Join("; ", compiled.Diagnostics.Select(d => d.Message)));
	}
	finally { Directory.Delete(root, recursive: true); }
});

Run("lexer filters bad tokens and terminates", () => {
	var lexer = new Lexer("pub fn main() { @@@ }");
	var tokens = lexer.Lex();
	Assert(tokens.Count != 0 && tokens[^1].Kind == SyntaxKind.EndOfFileToken, "missing EOF");
	Assert(tokens.All(token => token.Kind != SyntaxKind.BadToken), "BadToken leaked into parser stream");
});
Run("keywords are explicit", () => {
	Assert(SyntaxFacts.IsKeyword(SyntaxKind.PubKeyword), "pub must be a keyword");
	Assert(!SyntaxFacts.IsKeyword(SyntaxKind.IdentifierToken), "identifier must not be a keyword");
});
Run("diagnostic line map", () => {
	var source = new SourceText("a\nbb\nccc");
	Assert(source.GetLineIndex(4) == 1, "line index mismatch");
	var bounds = source.GetLineBounds(1);
	Assert(bounds == (2, 4), "line bounds mismatch");
});
Run("Low IR rejects use-before-definition", () => {
	var fn = new CyberLowFunction(
		"main", CyberLowType.I32, [], [CyberLowType.I32, CyberLowType.I32],
		[CyberLowInstruction.Move(0, 1), CyberLowInstruction.Return(0)]);
	var module = new CyberLowModule("test", [], [], [], [fn], 0);
	var rejected = false;
	try { CyberLowVerifier.Verify(module); }
	catch (InvalidOperationException) { rejected = true; }
	Assert(rejected, "invalid IR was accepted");
});
Run("Low IR identifies the branch which leaves a value uninitialized", () => {
	var fn = new CyberLowFunction(
		"conditional-def", CyberLowType.I32, [],
		[CyberLowType.Bool, CyberLowType.I32],
		[
			CyberLowInstruction.Const(0, 0),
			CyberLowInstruction.Branch(0, 2, 4),
			CyberLowInstruction.Const(1, 1),
			CyberLowInstruction.Jump(5),
			new CyberLowInstruction(CyberLowOp.Nop),
			CyberLowInstruction.Return(1)
		]);
	var module = new CyberLowModule("conditional-def", [CyberLowValue.Bool(true), CyberLowValue.I32(7)],
		[], [], [fn], CyberLowModule.NoEntryPoint);
	string? diagnostic = null;
	try { CyberLowVerifier.Verify(module); }
	catch (InvalidOperationException ex) { diagnostic = ex.Message; }
	Assert(diagnostic is not null &&
		diagnostic.Contains("uses value 1", StringComparison.Ordinal) &&
		diagnostic.Contains("Op = Return", StringComparison.Ordinal) &&
		diagnostic.Contains("Reachable predecessors", StringComparison.Ordinal) &&
		diagnostic.Contains("UNDEFINED", StringComparison.Ordinal) &&
		diagnostic.Contains("Definition sites", StringComparison.Ordinal) &&
		diagnostic.Contains("pc2/B", StringComparison.Ordinal),
		"Low IR verifier lost detailed branch-sensitive diagnostics: " + diagnostic);
});

Run("Low IR accepts parameter use", () => {
	var fn = new CyberLowFunction(
		"id", CyberLowType.I32, [CyberLowType.I32], [CyberLowType.I32],
		[CyberLowInstruction.Return(0)]);
	var module = new CyberLowModule("test", [], [], [], [fn], CyberLowModule.NoEntryPoint);
	CyberLowVerifier.Verify(module);
});

Run("interpolation keeps braces inside nested lexical constructs", () => {
	var parser = new Parser("$\"{format(\"}\", /* } */ value)}\"");
	var expression = parser.ParseExpressionFragment();
	Assert(parser.Diagnostics.Count == 0, string.Join("; ", parser.Diagnostics.Select(d => d.Message)));
	Assert(expression is InterpolatedStringExpressionSyntax value && value.Parts.OfType<InterpolatedStringExpressionPartSyntax>().Count() == 1, "interpolation was not represented as first-class syntax");
});
Run("Low IR opcode descriptors are exhaustive", () => {
	foreach (var op in Enum.GetValues<CyberLowOp>())
		Assert(CyberLowOpInfo.TryGet(op, out _), $"missing descriptor for {op}");
});
Run("target model is canonical", () => {
	var windows = CyberTargetDataModel.Resolve(new CyberTargetOptions(Triple: "x86_64-pc-windows-msvc"));
	Assert(windows.Architecture == "x64" && windows.PointerBits == 64 && windows.OperatingSystem == "windows" && windows.UsesWindowsAbi, "Windows target facts mismatch");
	var linuxArm = CyberTargetDataModel.Resolve(new CyberTargetOptions(Triple: "aarch64-unknown-linux-gnu"));
	Assert(linuxArm.Architecture == "arm64" && linuxArm.PointerBits == 64 && linuxArm.Endian == "little", "Linux arm64 target facts mismatch");
});


Run("mobile target model distinguishes Android and iOS from Linux/macOS", () => {
	var android = CyberTargetDataModel.Resolve(new CyberTargetOptions(Triple: "aarch64-linux-android26"));
	Assert(android.OperatingSystem == "android" && android.Architecture == "arm64" && android.PointerBits == 64 && !android.UsesWindowsAbi, "Android ABI target facts mismatch");
	var ios = CyberTargetDataModel.Resolve(new CyberTargetOptions(Triple: "arm64-apple-ios16.0"));
	Assert(ios.OperatingSystem == "ios" && ios.PointerBits == 64, "iOS device target facts mismatch");
	var iosSimulator = CyberTargetDataModel.Resolve(new CyberTargetOptions(Triple: "arm64-apple-ios16.0-simulator"));
	Assert(iosSimulator.OperatingSystem == "ios", "iOS simulator target facts mismatch");
	var linux = CyberTargetDataModel.Resolve(new CyberTargetOptions(Triple: "aarch64-unknown-linux-gnu"));
	Assert(linux.OperatingSystem == "linux", "Linux target incorrectly classified");
	var mac = CyberTargetDataModel.Resolve(new CyberTargetOptions(Triple: "arm64-apple-darwin"));
	Assert(mac.OperatingSystem == "macos", "macOS target incorrectly classified");
});

Run("sandbox capabilities cover time, entropy and filesystem", () => {
	Assert(CyberSandboxOptions.Trusted.AllowEntropy, "trusted profile must allow OS entropy");
	Assert(!CyberSandboxOptions.GameScript.AllowEntropy, "gameScript must deny OS entropy by default");
	Assert(!CyberSandboxOptions.DeterministicGameScript.AllowOperatingSystemTime, "deterministic profile must deny OS time");
	Assert(LumineSecurityPolicy.RequiredCapabilityForHostImport("cyber.sys.console.write_bytes") == LumineCapability.Console, "console capability mapping mismatch");
	Assert(LumineSecurityPolicy.RequiredCapabilityForHostImport("cyber.random.secure.fill") == LumineCapability.Entropy, "secure RNG capability mapping mismatch");
	Assert(LumineSecurityPolicy.RequiredCapabilityForHostImport("cyber.time.monotonic.ns") == LumineCapability.OperatingSystemTime, "monotonic clock capability mapping mismatch");
	Assert(LumineSecurityPolicy.RequiredCapabilityForHostImport("cyber.fs.file.read_all") == LumineCapability.FileSystem, "filesystem capability mapping mismatch");
	Assert(LumineSecurityPolicy.RequiredCapabilityForHostImport("cyber.env.variable.read") == LumineCapability.Environment, "environment capability mapping mismatch");
});

Run("C-style casts and as casts parse to the same semantic node", () => {
	foreach (var text in new[] { "(i32)value", "(i32)(value + 2u32)", "(u8*)pointer", "(VkResult)status", "(i32)-value", "(fn*()->void)raw" }) {
		var parser = new Parser(text);
		var expression = parser.ParseExpressionFragment();
		Assert(parser.Diagnostics.Count == 0, $"{text}: {string.Join("; ", parser.Diagnostics.Select(d => d.Message))}");
		Assert(expression is CastExpressionSyntax, $"Expected cast expression for {text}");
	}

	foreach (var text in new[] { "(value) * count", "(value) & mask", "(value).Length", "(callable)(argument)", "(x + y)", "(value) + count" }) {
		var parser = new Parser(text);
		var expression = parser.ParseExpressionFragment();
		Assert(parser.Diagnostics.Count == 0, $"{text}: {string.Join("; ", parser.Diagnostics.Select(d => d.Message))}");
		Assert(expression is not CastExpressionSyntax, $"Grouping changed into cast: {text}");
	}

	var precedence = new Parser("(i32)value + count");
	Assert(precedence.ParseExpressionFragment() is BinaryExpressionSyntax
		{ OperatorKind: SyntaxKind.PlusToken, Left: CastExpressionSyntax },
		"Prefix cast must bind before addition.");
	Assert(precedence.Diagnostics.Count == 0, string.Join("; ", precedence.Diagnostics.Select(d => d.Message)));
});
Run("C-style numeric cast and unary bitwise complement lower to Low IR", () => {
	var directory = Path.Combine(Path.GetTempPath(), "cyber-c-style-casts-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(directory);
	try {
        File.WriteAllText(Path.Combine(directory, "main.cyber"), """
            fn main() -> i32 {
                var source: u32 = 5u32;
                var result = (i32)source;
                var flipped = ~0u32;
                return result + (flipped as~ i32);
            }
            """);
		var path = Path.Combine(directory, "CastProbe.cyberproj");
		File.WriteAllText(path,
            """
            {"name":"CastProbe","root":"main.cyber","outputType":"exe","language":"freestanding","target":"lumine"}
            """);
		var compilation = CyberLowCompilation.Build(CyberProjectLoader.Load(path));
		Assert(compilation.Success && compilation.Module is not null,
			string.Join("; ", compilation.Diagnostics.Select(d => d.Message)));
		CyberLowVerifier.Verify(compilation.Module!);
		Assert(compilation.Module!.Functions.Any(fn => fn.Code.Any(op => op.Op == CyberLowOp.BitXor)),
			"Unary ~ must lower to a typed BitXor with an all-ones mask.");
	}
	finally { Directory.Delete(directory, recursive: true); }
});
Run("cast-multiplication disambiguates from pointer types", () => {
	foreach (var text in new[] {
		"(7usize - b) as u64 * 8u64",
		"value as u64 * count",
		"value as u64 * (8u64)",
	}) {
		var parser = new Parser(text);
		var expression = parser.ParseExpressionFragment();
		Assert(parser.Diagnostics.Count == 0, $"{text}: {string.Join("; ", parser.Diagnostics.Select(d => d.Message))}");
		Assert(expression is BinaryExpressionSyntax {
				OperatorKind: SyntaxKind.StarToken,
				Left: CastExpressionSyntax { TargetType: NamedTypeSyntax { Name: "u64" } }
			}, $"Expected (value as u64) * operand: {text}");
	}
});
Run("as casts bind to the operand rather than the surrounding arithmetic", () => {
	foreach (var text in new[] {
		"computed + packetBytes as i32",
		"computed + packetBytes as i32 + countOffset as i32"
	}) {
		var parser = new Parser(text);
		var expression = parser.ParseExpressionFragment();
		Assert(parser.Diagnostics.Count == 0, $"{text}: {string.Join("; ", parser.Diagnostics.Select(d => d.Message))}");
		Assert(expression is BinaryExpressionSyntax {
				OperatorKind: SyntaxKind.PlusToken,
				Right: CastExpressionSyntax { TargetType: NamedTypeSyntax { Name: "i32" } }
			}, $"Numeric operand cast must bind before addition: {text}");
	}

	var wholeParser = new Parser("(computed + packetBytes) as i32");
	var whole = wholeParser.ParseExpressionFragment();
	Assert(wholeParser.Diagnostics.Count == 0 && whole is CastExpressionSyntax {
			Expression: ParenthesizedExpressionSyntax { Expression: BinaryExpressionSyntax { OperatorKind: SyntaxKind.PlusToken } }
		}, "Explicit parentheses must still allow casting the entire arithmetic expression");
});
Run("SHA-256 bit-length tail expression parses", () => {
	var parser = new Parser("(bitLength >> ((7usize - b) as u64 * 8u64)) as u8");
	var expression = parser.ParseExpressionFragment();
	Assert(parser.Diagnostics.Count == 0, string.Join("; ", parser.Diagnostics.Select(d => d.Message)));
	Assert(expression is CastExpressionSyntax { TargetType: NamedTypeSyntax { Name: "u8" } },
		"SHA-256 trailer must cast the shift result to byte");
});
Run("cast to pointer and pointer type declarations remain valid", () => {
	foreach (var text in new[] { "buffer as u8*", "buffer as void**" }) {
		var parser = new Parser(text);
		var expression = parser.ParseExpressionFragment();
		Assert(parser.Diagnostics.Count == 0, $"{text}: {string.Join("; ", parser.Diagnostics.Select(d => d.Message))}");
		Assert(expression is CastExpressionSyntax { TargetType: PointerTypeSyntax }, $"Pointer cast lost: {text}");
	}
	var multiplyParser = new Parser("buffer as u8* * count");
	var multipliedPointer = multiplyParser.ParseExpressionFragment();
	Assert(multiplyParser.Diagnostics.Count == 0, string.Join("; ", multiplyParser.Diagnostics.Select(d => d.Message)));
	Assert(multipliedPointer is BinaryExpressionSyntax {
			OperatorKind: SyntaxKind.StarToken,
			Left: CastExpressionSyntax { TargetType: PointerTypeSyntax }
		}, "Explicit pointer cast and subsequent multiplication must remain distinct");
	var typeParser = new Parser("u8**");
	var parsedType = typeParser.ParseTypeFragment();
	Assert(typeParser.Diagnostics.Count == 0 && parsedType is PointerTypeSyntax { ElementType: PointerTypeSyntax },
		"Pointer declarations must remain unaffected");
});

Run("standard library sources parse without syntax diagnostics", () => {
	var current = new DirectoryInfo(AppContext.BaseDirectory);
	DirectoryInfo? root = null;
	while (current is not null) {
		if (Directory.Exists(Path.Combine(current.FullName, "stdlib", "src"))) {
			root = current;
			break;
		}
		current = current.Parent;
	}
	Assert(root is not null, "repository root not found from test output directory");
	var standardLibrary = Path.Combine(root!.FullName, "stdlib", "src");
	var sources = Directory.GetFiles(standardLibrary, "*.cyber", SearchOption.TopDirectoryOnly);
	Assert(sources.Length >= 28, "extended standard library modules are missing");
	foreach (var source in sources) {
		var tree = SyntaxTree.ParseFile(source);
		Assert(tree.Diagnostics.Count == 0, $"{Path.GetFileName(source)}: {string.Join("; ", tree.Diagnostics.Select(d => d.Message))}");
	}
});

// C ABI/Vulkan constructor field initialization must be recognized directly
// inside `new`, without repeating the receiving variable on every assignment.
Run("constructor member initializer parses assignment, colon and dotted forms", () => {
	var parser = new Parser("new VkDeviceCreateInfo() { sType = 3; .pNext: null, flags: 0, }");
	var expression = parser.ParseExpressionFragment();
	Assert(parser.Diagnostics.Count == 0,
		string.Join("; ", parser.Diagnostics.Select(d => d.Message)));
	Assert(expression is NewExpressionSyntax {
			Type: NamedTypeSyntax { Name: "VkDeviceCreateInfo" },
			Arguments.Count: 0,
			Initializers.Count: 3
		}, "new expression did not preserve the constructor initializer block");
	var created = (NewExpressionSyntax)expression;
	Assert(created.Initializers.Select(item => item.Name).SequenceEqual(["sType", "pNext", "flags"]),
		"initializer syntax lost an ABI member name");
	Assert(created.Initializers[1].Value is LiteralExpressionSyntax,
		"null field initializer was not parsed as a value");

	var noParentheses = new Parser("new Settings { @type = 1; enabled: true; }");
	var shorthand = noParentheses.ParseExpressionFragment();
	Assert(noParentheses.Diagnostics.Count == 0 && shorthand is NewExpressionSyntax { Initializers.Count: 2 },
		"new Type { ... } or escaped field identifiers failed to parse");
});

Run("C ABI constructor initializer lowers Vulkan-shaped field assignments", () => {
	var dir = Path.Combine(Path.GetTempPath(), "cyber-ctor-fields-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(dir);
	try {
        File.WriteAllText(Path.Combine(dir, "main.cyber"), """
            [Layout(.C)] struct VkDeviceCreateInfo {
                var sType: i32;
                var pNext: void*?;
                var flags: u32;
                var queueCreateInfoCount: u32;
                var pQueueCreateInfos: i32*;
                var enabledLayerCount: u32;
                var ppEnabledLayerNames: void*?;
                var enabledExtensionCount: u32;
                var ppEnabledExtensionNames: void*?;
                var pEnabledFeatures: void*?;
            }
            fn main() -> i32 {
                var queueInfo: i32 = 7;
                var deviceInfo = new VkDeviceCreateInfo() {
                    sType = 3;
                    pNext = null;
                    .flags: 0;
                    queueCreateInfoCount = 1;
                    pQueueCreateInfos = &queueInfo;
                    enabledLayerCount = 0;
                    ppEnabledLayerNames = null;
                    enabledExtensionCount = 0;
                    ppEnabledExtensionNames = null;
                    pEnabledFeatures = null;
                };
                return deviceInfo.sType + (deviceInfo.queueCreateInfoCount as! i32);
            }
            """);
		var projectFile = Path.Combine(dir, "VkInitializer.cyberproj");
		File.WriteAllText(projectFile,
            """
            {"name":"VkInitializer","root":"main.cyber","outputType":"exe","language":"freestanding","target":"lumine"}
            """);
		var result = CyberLowCompilation.Build(CyberProjectLoader.Load(projectFile));
		Assert(result.Success && result.Module is not null,
			string.Join("; ", result.Diagnostics.Select(d => d.Message)));
		CyberLowVerifier.Verify(result.Module!);
	}
	finally { Directory.Delete(dir, recursive: true); }
});

// Raw C ABI pointer nullability is explicit: optional C pointers accept null,
// while non-null pointers still reject it in constructor initializer blocks.
Run("C ABI constructor initializer rejects null for non-null raw pointers", () => {
	var dir = Path.Combine(Path.GetTempPath(), "cyber-ctor-nonnull-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(dir);
	try {
        File.WriteAllText(Path.Combine(dir, "main.cyber"), """
            [Layout(.C)] struct NonNullFields { var required: void*; }
            fn main() -> i32 {
                var value = new NonNullFields() { required = null; };
                return 0;
            }
            """);
		var projectFile = Path.Combine(dir, "NonNullInitializer.cyberproj");
		File.WriteAllText(projectFile,
            """
            {"root":"main.cyber","outputType":"exe","language":"freestanding","target":"lumine"}
            """);
		var result = CyberLowCompilation.Build(CyberProjectLoader.Load(projectFile));
		Assert(!result.Success
			&& result.Diagnostics.Any(d => d.Message.Contains("Cannot assign null to non-nullable type", StringComparison.Ordinal)),
			"null must not implicitly initialize a non-nullable C ABI pointer");
	}
	finally { Directory.Delete(dir, recursive: true); }
});

Run("constructor initializer rejects unknown and duplicate C ABI fields", () => {
	var dir = Path.Combine(Path.GetTempPath(), "cyber-ctor-diagnostic-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(dir);
	try {
        File.WriteAllText(Path.Combine(dir, "main.cyber"), """
            [Layout(.C)] struct Packet { var flags: u32; }
            fn main() -> i32 {
                var packet = new Packet() { flags = 1; .flags: 2; notAField = 3; };
                return 0;
            }
            """);
		var projectFile = Path.Combine(dir, "InvalidInitializer.cyberproj");
		File.WriteAllText(projectFile,
            """
            {"name":"InvalidInitializer","root":"main.cyber","outputType":"exe","language":"freestanding","target":"lumine"}
            """);
		var result = CyberLowCompilation.Build(CyberProjectLoader.Load(projectFile));
		Assert(!result.Success && result.Diagnostics.Any(d => d.Message.Contains("initialized more than once", StringComparison.Ordinal))
			&& result.Diagnostics.Any(d => d.Message.Contains("no field named 'notAField'", StringComparison.Ordinal)),
			"duplicate and unknown ABI initializer members must produce diagnostics");
	}
	finally { Directory.Delete(dir, recursive: true); }
});

Run("module alias syntax retains importer and qualified member expressions", () => {
	var tree = SyntaxTree.Parse("import \"./module\" as helpers; fn main() -> i32 { return helpers.Add(1i32, 2i32); }");
	Assert(tree.Diagnostics.Count == 0, string.Join("; ", tree.Diagnostics.Select(d => d.Message)));
	var import = tree.Root.Members.OfType<ImportSyntax>().Single();
	Assert(import.Path == "./module" && import.Alias == "helpers", "module alias not preserved by parser");
});

Run("module aliases bind only their direct imported source", () => {
	var directory = Path.Combine(Path.GetTempPath(), "cyber-alias-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(directory);
	try {
		var root = Path.Combine(directory, "main.cyber");
		File.WriteAllText(root, "import \"./outer\" as outer; fn main() -> i32 { return outer.Add(1i32, 2i32); }");
		File.WriteAllText(Path.Combine(directory, "outer.cyber"),
			"import \"./inner\"; pub fn Add(a: i32, b: i32) -> i32 { return a + b; }");
		File.WriteAllText(Path.Combine(directory, "inner.cyber"), "pub fn Hidden() -> i32 { return 7i32; }");
		var graph = CyberSourceGraph.Load(root, directory);
		Assert(graph.Diagnostics.Count == 0, string.Join("; ", graph.Diagnostics.Select(d => d.Message)));
		var aliases = graph.ImportAliases.Where(a => a.ImporterPath == root && a.Alias == "outer").ToArray();
		Assert(aliases.Length == 1 && aliases[0].TargetPath == Path.Combine(directory, "outer.cyber"),
			"alias must point to directly imported file, not inner dependencies");
	}
	finally { Directory.Delete(directory, recursive: true); }
});

// Keep this marker visible in Windows logs to distinguish a fresh compiler test
// build from an older Release binary after applying an incremental patch.
Console.WriteLine("Cyber.Compiler regressions");
Run("alias-qualified call lowers using its imported module", () => {
	var directory = Path.Combine(Path.GetTempPath(), "cyber-alias-build-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(directory);
	try {
		File.WriteAllText(Path.Combine(directory, "main.cyber"),
			"import \"./arithmetic\" as math; fn main() -> i32 { return math.Add(10i32, 2i32); }");
		File.WriteAllText(Path.Combine(directory, "arithmetic.cyber"),
			"pub fn Add(a: i32, b: i32) -> i32 { return a + b; }");
		var projectFile = Path.Combine(directory, "Example.cyberproj");
		File.WriteAllText(projectFile,
			"{\"name\":\"Example\",\"root\":\"main.cyber\",\"outputType\":\"exe\",\"language\":\"freestanding\",\"target\":\"lumine\"}");
		var result = CyberLowCompilation.Build(CyberProjectLoader.Load(projectFile));
		Assert(result.Success, string.Join("; ", result.Diagnostics.Select(d => d.Message)));
	}
	finally { Directory.Delete(directory, recursive: true); }
});

Run("module aliases override similarly named runtime builtins", () => {
	var dir = Path.Combine(Path.GetTempPath(), "cyber-alias-builtin-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(dir);
	try {
		File.WriteAllText(Path.Combine(dir, "main.cyber"),
			"import \"./tasklib\" as Task; fn main() -> i32 { return Task.completed(5i32); }");
		File.WriteAllText(Path.Combine(dir, "tasklib.cyber"),
			"pub fn completed(n: i32) -> i32 { return n + 1; }");
		var path = Path.Combine(dir, "AliasBuiltin.cyberproj");
		File.WriteAllText(path,
			"{\"name\":\"AliasBuiltin\",\"root\":\"main.cyber\",\"outputType\":\"exe\",\"language\":\"freestanding\",\"target\":\"lumine\"}");
		var result = CyberCompilation.Build(CyberProjectLoader.Load(path));
		Assert(result.Success && result.Assembly is not null,
			string.Join("; ", result.Diagnostics.Select(d => d.Message)));
		using var vm = new LumineVm(result.Assembly!);
		Assert(vm.Run().AsI64() == 6, "runtime builtin shadowed a module alias");
	}
	finally { Directory.Delete(dir, recursive: true); }
});

// 0.13 module-scoped overload regression. Two files may now declare the same
// top-level signature, but aliases must choose the correct implementation.
Run("module aliases isolate identical function signatures", () => {
	var dir = Path.Combine(Path.GetTempPath(), "cyber-module-overload-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(dir);
	try {
		File.WriteAllText(Path.Combine(dir, "main.cyber"),
			"import \"./first\" as a; import \"./second\" as b; fn main() -> i32 { return a.Add(3) + b.Add(3); }");
		File.WriteAllText(Path.Combine(dir, "first.cyber"),
			"pub fn Add(n: i32) -> i32 { return n + 1; }");
		File.WriteAllText(Path.Combine(dir, "second.cyber"),
			"pub fn Add(n: i32) -> i32 { return n + 10; }");
		var projectFile = Path.Combine(dir, "ModuleOverloads.cyberproj");
		File.WriteAllText(projectFile,
			"{\"name\":\"ModuleOverloads\",\"root\":\"main.cyber\",\"outputType\":\"exe\",\"language\":\"freestanding\",\"target\":\"lumine\"}");
		var compiled = CyberCompilation.Build(CyberProjectLoader.Load(projectFile));
		Assert(compiled.Success && compiled.Assembly is not null,
			string.Join("; ", compiled.Diagnostics.Select(d => d.Message)));
		using var vm = new LumineVm(compiled.Assembly!);
		Assert(vm.Run().AsI64() == 17, "alias resolved a function from the wrong module");
	}
	finally { Directory.Delete(dir, recursive: true); }
});

Run("native LLVM preserves distinct identities for duplicate module functions", () => {
	var dir = Path.Combine(Path.GetTempPath(), "cyber-module-llvm-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(dir);
	try {
		File.WriteAllText(Path.Combine(dir, "main.cyber"),
			"import \"./first\" as a; import \"./second\" as b; fn main() -> i32 { return a.Add(1) + b.Add(2); }");
		File.WriteAllText(Path.Combine(dir, "first.cyber"),
			"pub fn Add(x: i32) -> i32 { return x + 1; }");
		File.WriteAllText(Path.Combine(dir, "second.cyber"),
			"pub fn Add(x: i32) -> i32 { return x + 10; }");
		var projectFile = Path.Combine(dir, "ModulesNative.cyberproj");
		File.WriteAllText(projectFile,
			"{\"name\":\"ModulesNative\",\"root\":\"main.cyber\",\"outputType\":\"exe\",\"language\":\"freestanding\",\"target\":{\"runtime\":\"native\",\"backend\":\"llvm\",\"triple\":\"x86_64-unknown-linux-gnu\"}}");
		var project = CyberProjectLoader.Load(projectFile);
		var result = CyberLowCompilation.Build(project);
		Assert(result.Success && result.Module is not null,
			string.Join("; ", result.Diagnostics.Select(d => d.Message)));
		Assert(result.Module!.Functions.Count(f => f.Name.Contains("Add", StringComparison.Ordinal)) == 2,
			"both module implementations must have distinct IR entries");
		var ir = Cyber.Compiler.Backends.Llvm.LlvmBackend.Emit(project, result.Module!);
		Assert(ir.Contains("__cyber_module_Add_", StringComparison.Ordinal),
			"native LLVM emitted no file-qualified symbol for the second module");
	}
	finally { Directory.Delete(dir, recursive: true); }
});

Run("module aliases isolate identical generic function signatures", () => {
	var dir = Path.Combine(Path.GetTempPath(), "cyber-generic-module-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(dir);
	try {
		File.WriteAllText(Path.Combine(dir, "main.cyber"),
			"import \"./first\" as a; import \"./second\" as b; fn main() -> i32 { return a.Translate<i32>(3) + b.Translate<i32>(3); }");
		File.WriteAllText(Path.Combine(dir, "first.cyber"),
			"pub fn Translate<T>(n: T) -> T { return n; }");
		File.WriteAllText(Path.Combine(dir, "second.cyber"),
			"pub fn Translate<T>(n: T) -> T { return n; }");
		var projectFile = Path.Combine(dir, "GenericModules.cyberproj");
		File.WriteAllText(projectFile,
			"{\"name\":\"GenericModules\",\"root\":\"main.cyber\",\"outputType\":\"exe\",\"language\":\"freestanding\",\"target\":\"lumine\"}");
		var compiled = CyberCompilation.Build(CyberProjectLoader.Load(projectFile));
		Assert(compiled.Success && compiled.Assembly is not null,
			string.Join("; ", compiled.Diagnostics.Select(d => d.Message)));
		using var vm = new LumineVm(compiled.Assembly!);
		Assert(vm.Run().AsI64() == 6, "generic specialization bound across module boundaries");
	}
	finally { Directory.Delete(dir, recursive: true); }
});

Run("duplicate signatures inside one module are diagnosed", () => {
	var dir = Path.Combine(Path.GetTempPath(), "cyber-same-module-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(dir);
	try {
		File.WriteAllText(Path.Combine(dir, "main.cyber"),
			"fn Add(n: i32) -> i32 { return n; } fn Add(n: i32) -> i32 { return n + 1; } fn main() -> i32 { return 0; }");
		var projectFile = Path.Combine(dir, "Duplicate.cyberproj");
		File.WriteAllText(projectFile,
			"{\"name\":\"Duplicate\",\"root\":\"main.cyber\",\"outputType\":\"exe\",\"language\":\"freestanding\",\"target\":\"lumine\"}");
		var compilation = CyberLowCompilation.Build(CyberProjectLoader.Load(projectFile));
		Assert(!compilation.Success && compilation.Diagnostics.Any(d => d.Message.Contains("Duplicate overload", StringComparison.Ordinal)),
			"duplicate signature in the same source file was incorrectly allowed");
	}
	finally { Directory.Delete(dir, recursive: true); }
});

Run("module alias cannot reach a private declaration", () => {
	var dir = Path.Combine(Path.GetTempPath(), "cyber-module-visibility-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(dir);
	try {
		File.WriteAllText(Path.Combine(dir, "main.cyber"),
			"import \"./api\" as api; fn main() -> i32 { return api.Hidden(); }");
		File.WriteAllText(Path.Combine(dir, "api.cyber"),
			"priv fn Hidden() -> i32 { return 1; }");
		var projectFile = Path.Combine(dir, "Private.cyberproj");
		File.WriteAllText(projectFile,
			"{\"name\":\"Private\",\"root\":\"main.cyber\",\"outputType\":\"exe\",\"language\":\"freestanding\",\"target\":\"lumine\"}");
		var compiled = CyberLowCompilation.Build(CyberProjectLoader.Load(projectFile));
		Assert(!compiled.Success && compiled.Diagnostics.Any(d => d.Message.Contains("no exported declaration", StringComparison.Ordinal)),
			"private module function must not be exposed by an import alias");
	}
	finally { Directory.Delete(dir, recursive: true); }
});

Run("private overload is not exposed through an otherwise public module function", () => {
	var dir = Path.Combine(Path.GetTempPath(), "cyber-module-private-overload-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(dir);
	try {
		File.WriteAllText(Path.Combine(dir, "main.cyber"),
			"import \"./api\" as api; fn main() -> i32 { return api.Add(2i64); }");
		File.WriteAllText(Path.Combine(dir, "api.cyber"),
			"pub fn Add(n: i32) -> i32 { return 1; } priv fn Add(n: i64) -> i32 { return 2; }");
		var projectFile = Path.Combine(dir, "OverloadPrivacy.cyberproj");
		File.WriteAllText(projectFile,
			"{\"name\":\"OverloadPrivacy\",\"root\":\"main.cyber\",\"outputType\":\"exe\",\"language\":\"freestanding\",\"target\":\"lumine\"}");
		var compiled = CyberLowCompilation.Build(CyberProjectLoader.Load(projectFile));
		Assert(!compiled.Success, "private overload was incorrectly exposed through a public overload");
	}
	finally { Directory.Delete(dir, recursive: true); }
});

Run("local module overload is preferred for unqualified calls", () => {
	var dir = Path.Combine(Path.GetTempPath(), "cyber-module-local-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(dir);
	try {
		File.WriteAllText(Path.Combine(dir, "main.cyber"),
			"import \"./extra\" as extra; fn Add(n: i32) -> i32 { return n + 2; } fn main() -> i32 { return Add(3) + extra.Add(3); }");
		File.WriteAllText(Path.Combine(dir, "extra.cyber"),
			"pub fn Add(n: i32) -> i32 { return n + 5; }");
		var projectFile = Path.Combine(dir, "Local.cyberproj");
		File.WriteAllText(projectFile,
			"{\"name\":\"Local\",\"root\":\"main.cyber\",\"outputType\":\"exe\",\"language\":\"freestanding\",\"target\":\"lumine\"}");
		var compiled = CyberCompilation.Build(CyberProjectLoader.Load(projectFile));
		Assert(compiled.Success && compiled.Assembly is not null,
			string.Join("; ", compiled.Diagnostics.Select(d => d.Message)));
		using var vm = new LumineVm(compiled.Assembly!);
		Assert(vm.Run().AsI64() == 13, "unqualified call did not select its local module");
	}
	finally { Directory.Delete(dir, recursive: true); }
});

Run("CYLIB loader rejects fuzz input without escaping validation", () => {
	var random = new Random(0x43594245);
	var root = Path.Combine(Path.GetTempPath(), "cyber-cylib-fuzz-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(root);
	try {
		for (var i = 0; i < 128; i++) {
			var bytes = new byte[random.Next(0, 4096)];
			random.NextBytes(bytes);
			var path = Path.Combine(root, i + ".cylib");
			File.WriteAllBytes(path, bytes);
			try { _ = CyberCompiledLibrary.Load(path); }
			catch (Exception ex) when (ex is InvalidDataException or IOException or ArgumentException or EndOfStreamException) { }
		}
	}
	finally { Directory.Delete(root, recursive: true); }
});

// Numeric literal inference is checked in both the lexer and full Low IR lowering.
Run("f suffix means f32 without changing hexadecimal f digits", () => {
	var lexed = new Lexer("4f 4.25f 1e2f 4f32 4f64 0xff 0xaf32").Lex()
		.Where(token => token.Kind == SyntaxKind.NumberToken).ToArray();
	Assert(lexed.Length == 7, "numeric tokens were split by an f suffix");
	Assert(lexed[0].Value is double first && first == 4d, "4f must lex as a floating-point literal");
	Assert(lexed[1].Value is double fraction && fraction == 4.25d, "fractional f32 literal failed");
	Assert(lexed[2].Value is double exponent && exponent == 100d, "scientific f32 literal failed");
	Assert(lexed[5].Value is ulong hex && hex == 255, "hexadecimal digit f was treated as a suffix");
	Assert(lexed[6].Value is ulong hexMore && hexMore == 0xaf32, "hex literal ending in f32 was treated as typed float");
	Assert(new Lexer("2.5f 1e3f 0xff").Lex().Last().Kind == SyntaxKind.EndOfFileToken,
		"numeric lexer failed to terminate");
});

Run("numeric literals use target types in globals, functions and arithmetic", () => {
	var directory = Path.Combine(Path.GetTempPath(), "cyber-context-num-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(directory);
	try {
		File.WriteAllText(Path.Combine(directory, "main.cyber"),
			"var small: i16 = 4; var bytes: u8 = 9; var pos: f32 = 4; var precise: f64 = 4; " +
			"fn take(x: f32) -> f32 { return x + 4; } " +
			"fn get() -> f32 { return 4; } " +
			"fn main() -> i32 { " +
			"let count: i16 = small + 4; let reversed: i16 = 4 + small; " +
			"let value: f32 = take(4) + get() + 4f; let fractional: f32 = 1.25f; " +
			"let accurate: f64 = 1.25; let hexValue: i16 = 0xff; " +
			"let inferredFromGlobal = 4 + pos; " +
			"return 0; }");
		var projectFile = Path.Combine(directory, "Numeric.cyberproj");
		File.WriteAllText(projectFile,
			"{\"name\":\"Numeric\",\"root\":\"main.cyber\",\"outputType\":\"exe\",\"language\":\"freestanding\",\"target\":\"lumine\"}");
		var low = CyberLowCompilation.Build(CyberProjectLoader.Load(projectFile));
		Assert(low.Success && low.Module is not null,
			string.Join("; ", low.Diagnostics.Select(d => d.Message)));
		Assert(low.Module!.Globals.Length == 4, "expected four contextually typed globals");
		Assert(low.Module.Globals[0].InitialValue.Type == CyberLowType.I16, "small: i16 = 4 did not infer i16");
		Assert(low.Module.Globals[1].InitialValue.Type == CyberLowType.U8, "bytes: u8 = 9 did not infer u8");
		Assert(low.Module.Globals[2].InitialValue.Type == CyberLowType.F32, "pos: f32 = 4 did not infer f32");
		Assert(low.Module.Globals[3].InitialValue.Type == CyberLowType.F64, "precise: f64 = 4 did not infer f64");
	}
	finally { Directory.Delete(directory, recursive: true); }
});

Run("numeric literal overflow and explicit suffix constraints remain enforced", () => {
	var directory = Path.Combine(Path.GetTempPath(), "cyber-context-range-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(directory);
	try {
		var projectFile = Path.Combine(directory, "Range.cyberproj");
		File.WriteAllText(projectFile,
			"{\"name\":\"Range\",\"root\":\"main.cyber\",\"outputType\":\"exe\",\"language\":\"freestanding\",\"target\":\"lumine\"}");
		foreach (var source in new[] {
			"var bad: u8 = 256; fn main() -> i32 { return 0; }",
			"var bad: i16 = 4i32; fn main() -> i32 { return 0; }",
			"var bad: f32 = 4e39f; fn main() -> i32 { return 0; }",
			"fn main() -> i32 { let bad: i16 = 4i32; return 0; }",
			"fn main() -> i32 { let integer: i32 = 4; let bad: f32 = integer; return 0; }"
		}) {
			File.WriteAllText(Path.Combine(directory, "main.cyber"), source);
			var low = CyberLowCompilation.Build(CyberProjectLoader.Load(projectFile));
			Assert(!low.Success, $"invalid numeric literal was accepted: {source}");
		}
	}
	finally { Directory.Delete(directory, recursive: true); }
});

Run("global scalar storage lowers to LLVM and Lumine", () => {
	var directory = Path.Combine(Path.GetTempPath(), "cyber-global-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(directory);
	try {
		var root = Path.Combine(directory, "main.cyber");
		File.WriteAllText(root, "var counter: i32 = 5i32; fn main() -> i32 { counter += 1i32; return counter; }");
		var file = Path.Combine(directory, "Example.cyberproj");
		File.WriteAllText(file,
			"{\"name\":\"Example\",\"root\":\"main.cyber\",\"outputType\":\"exe\",\"language\":\"freestanding\",\"target\":\"lumine\"}");
		var project = CyberProjectLoader.Load(file);
		var low = CyberLowCompilation.Build(project);
		Assert(low.Success && low.Module is not null, string.Join("; ", low.Diagnostics.Select(d => d.Message)));
		Assert(low.Module!.Globals.Length == 1 && low.Module.Globals[0].InitialValue.Bits == 5,
			"mutable module global missing from Low IR");
		Assert(low.Module.Functions.Any(f => f.Code.Any(i => i.Op == CyberLowOp.GlobalAddress)),
			"global address not lowered");
		var compiled = CyberCompilation.Build(project);
		Assert(compiled.Success && compiled.Assembly is not null, string.Join("; ", compiled.Diagnostics.Select(d => d.Message)));
		using var buffer = new MemoryStream();
		LumineAssemblyFormat.Write(buffer, compiled.Assembly!);
		var bytes = buffer.ToArray();
		Assert(bytes[4] == 1 && bytes[5] == 0, "LUMN public header must use v1");
		bytes[4] = 6;
		using var obsolete = new MemoryStream(bytes);
		var obsoleteRejected = false;
		try {
			_ = LumineAssemblyFormat.Read(obsolete);
		} catch (LumineLoadException) {
			obsoleteRejected = true;
		}
		Assert(obsoleteRejected, "pre-public LUMN v6 must be rejected");
		buffer.Position = 0;
		var restored = LumineAssemblyFormat.Read(buffer);
		Assert(restored.Globals.Length == 1, "Lumine v1 globals serialization failed");
		using (var vm = new LumineVm(restored)) {
			Assert(vm.Run().AsI64() == 6, "first VM call did not see initialized global");
			Assert(vm.Run().AsI64() == 7, "global did not persist between calls");
		}
		using (var vm = new LumineVm(restored))
			Assert(vm.Run().AsI64() == 6, "VMs unexpectedly share mutable global memory");
	}
	finally { Directory.Delete(directory, recursive: true); }
});

Run("immutable global assignment reports a diagnostic", () => {
	var dir = Path.Combine(Path.GetTempPath(), "cyber-global-let-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(dir);
	try {
		File.WriteAllText(Path.Combine(dir, "main.cyber"),
			"let answer: i32 = 42i32; fn main() -> i32 { answer = 4i32; return answer; }");
		var projectFile = Path.Combine(dir, "Sample.cyberproj");
		File.WriteAllText(projectFile,
			"{\"name\":\"Sample\",\"root\":\"main.cyber\",\"outputType\":\"exe\",\"language\":\"freestanding\",\"target\":\"lumine\"}");
		var built = CyberLowCompilation.Build(CyberProjectLoader.Load(projectFile));
		Assert(!built.Success && built.Diagnostics.Any(d => d.Message.Contains("immutable", StringComparison.OrdinalIgnoreCase)),
			"assignment to let global must fail");
	}
	finally { Directory.Delete(dir, recursive: true); }
});

Run("native LLVM globals have real module storage", () => {
	var dir = Path.Combine(Path.GetTempPath(), "cyber-global-native-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(dir);
	try {
		File.WriteAllText(Path.Combine(dir, "main.cyber"),
			"var counter: i32 = 3i32; fn main() -> i32 { counter += 2i32; return counter; }");
		var projectFile = Path.Combine(dir, "Native.cyberproj");
		File.WriteAllText(projectFile,
			"{\"name\":\"Native\",\"root\":\"main.cyber\",\"outputType\":\"exe\",\"language\":\"freestanding\",\"target\":{\"runtime\":\"native\",\"backend\":\"llvm\",\"triple\":\"x86_64-unknown-linux-gnu\"}}");
		var project = CyberProjectLoader.Load(projectFile);
		var lowered = CyberLowCompilation.Build(project);
		Assert(lowered.Success && lowered.Module is not null, string.Join("; ", lowered.Diagnostics.Select(d => d.Message)));
		var ir = Cyber.Compiler.Backends.Llvm.LlvmBackend.Emit(project, lowered.Module!);
		Assert(ir.Contains("@__cyber_global_0 = global i32 3", StringComparison.Ordinal),
			"LLVM global must be initialized once");
	}
	finally { Directory.Delete(dir, recursive: true); }
});

Run("non-generic static scalar fields lower through VM-global storage", () => {
	var dir = Path.Combine(Path.GetTempPath(), "cyber-static-global-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(dir);
	try {
		File.WriteAllText(Path.Combine(dir, "main.cyber"),
			"struct Counter { pub static var Value: i32 = 9i32; } fn main() -> i32 { Counter.Value += 1i32; return Counter.Value; }");
		var path = Path.Combine(dir, "Static.cyberproj");
		File.WriteAllText(path,
			"{\"name\":\"Static\",\"root\":\"main.cyber\",\"outputType\":\"exe\",\"language\":\"freestanding\",\"target\":\"lumine\"}");
		var project = CyberProjectLoader.Load(path);
		var lowered = CyberLowCompilation.Build(project);
		Assert(lowered.Success && lowered.Module is not null,
			string.Join("; ", lowered.Diagnostics.Select(d => d.Message)));
		Assert(lowered.Module!.Globals.Any(g => g.Name == "Counter.Value"),
			"static Counter.Value was not registered as a runtime global");
		var compiled = CyberCompilation.Build(project);
		Assert(compiled.Success && compiled.Assembly is not null,
			string.Join("; ", compiled.Diagnostics.Select(d => d.Message)));
		using var vm = new LumineVm(compiled.Assembly!);
		Assert(vm.Run().AsI64() == 10, "first static-field update was not preserved");
		Assert(vm.Run().AsI64() == 11, "static-field storage did not persist across invocations");
	}
	finally { Directory.Delete(dir, recursive: true); }
});

Run("Lumine bounds and freed-memory access are checked", () => {
	var mem = new LumineMemory(initialSize: 64, maxBytes: 256);
	var ptr = mem.Alloc(8);
	mem.Store(ptr, LValue.I32(33));
	Assert(mem.Load(ptr, LType.I32).AsI64() == 33, "addressable scalar memory failed");
	mem.Free(ptr);
	var rejected = false;
	try { _ = mem.Load(ptr, LType.I32); }
	catch (LumineTrap) { rejected = true; }
	Assert(rejected, "access after free must trap");
	var nullRejected = false;
	try { _ = mem.Load(0, LType.I8); }
	catch (LumineTrap) { nullRejected = true; }
	Assert(nullRejected, "dereferencing null must trap");
});

Run("import alias resolves directly exported scalar globals", () => {
	var dir = Path.Combine(Path.GetTempPath(), "cyber-global-alias-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(dir);
	try {
		File.WriteAllText(Path.Combine(dir, "main.cyber"),
			"import \"./settings\" as settings; fn main() -> i32 { return settings.value; }");
		File.WriteAllText(Path.Combine(dir, "settings.cyber"), "pub var value: i32 = 12i32;");
		var projectFile = Path.Combine(dir, "Settings.cyberproj");
		File.WriteAllText(projectFile,
			"{\"name\":\"Settings\",\"root\":\"main.cyber\",\"outputType\":\"exe\",\"language\":\"freestanding\",\"target\":\"lumine\"}");
		var compilation = CyberCompilation.Build(CyberProjectLoader.Load(projectFile));
		Assert(compilation.Success && compilation.Assembly is not null,
			string.Join("; ", compilation.Diagnostics.Select(d => d.Message)));
		using var vm = new LumineVm(compilation.Assembly!);
		Assert(vm.Run().AsI64() == 12, "alias-qualified global did not resolve");
	}
	finally { Directory.Delete(dir, recursive: true); }
});

Run("import alias allows assignment to exported scalar globals", () => {
	var dir = Path.Combine(Path.GetTempPath(), "cyber-global-write-alias-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(dir);
	try {
		File.WriteAllText(Path.Combine(dir, "main.cyber"),
			"import \"./settings\" as settings; fn main() -> i32 { settings.value += 2i32; return settings.value; }");
		File.WriteAllText(Path.Combine(dir, "settings.cyber"), "pub var value: i32 = 5i32;");
		var path = Path.Combine(dir, "GlobalAliasWrite.cyberproj");
		File.WriteAllText(path,
			"{\"name\":\"GlobalAliasWrite\",\"root\":\"main.cyber\",\"outputType\":\"exe\",\"language\":\"freestanding\",\"target\":\"lumine\"}");
		var result = CyberCompilation.Build(CyberProjectLoader.Load(path));
		Assert(result.Success && result.Assembly is not null,
			string.Join("; ", result.Diagnostics.Select(d => d.Message)));
		using var vm = new LumineVm(result.Assembly!);
		Assert(vm.Run().AsI64() == 7, "alias-qualified global assignment lost the update");
	}
	finally { Directory.Delete(dir, recursive: true); }
});

Run("module global malformed index rejected before execution", () => {
	var fn = new CyberLowFunction("main", CyberLowType.Ptr, [], [CyberLowType.Ptr],
		[CyberLowInstruction.GlobalAddress(0, 1234), CyberLowInstruction.Return(0)]);
	var module = new CyberLowModule("invalid", [], [], [], [fn], 0);
	var failed = false;
	try { CyberLowVerifier.Verify(module); }
	catch (InvalidOperationException) { failed = true; }
	Assert(failed, "invalid global table index passed Low IR verifier");
});

Run("three Cyber language profiles and VM target constraints", () => {
	Assert(Enum.GetValues<CyberLanguageProfile>().Length == 3, "expected exactly three public language profiles");
	var dir = Path.Combine(Path.GetTempPath(), "cyber-profiles-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(dir);
	try {
		File.WriteAllText(Path.Combine(dir, "main.cyber"), "fn main() -> i32 { return 0; }");
		var file = Path.Combine(dir, "Profile.cyberproj");
		File.WriteAllText(file, "{\"root\":\"main.cyber\",\"target\":\"lumine\",\"language\":\"script\"}");
		Assert(CyberProjectLoader.Load(file).Language.Profile == CyberLanguageProfile.Script, "script should target LumineVM");
		File.WriteAllText(file, "{\"root\":\"main.cyber\",\"target\":\"lumine\",\"language\":\"standard\"}");
		var refused = false;
		try { _ = CyberProjectLoader.Load(file); }
		catch (InvalidDataException) { refused = true; }
		Assert(refused, "standard language profile must not target LumineVM");
		File.WriteAllText(file, "{\"root\":\"main.cyber\",\"target\":\"native\",\"language\":\"script\"}");
		refused = false;
		try { _ = CyberProjectLoader.Load(file); }
		catch (InvalidDataException) { refused = true; }
		Assert(refused, "script must not produce native targets");
		File.WriteAllText(file, "{\"root\":\"main.cyber\",\"target\":\"lumine\",\"language\":\"freestanding\"}");
		var legacy = CyberProjectLoader.Load(file);
		Assert(legacy.Language.Profile == CyberLanguageProfile.Script && legacy.Language.UsesPointerArrays,
			"legacy VM freestanding syntax must migrate to low-level Script bindings");
	}
	finally { Directory.Delete(dir, recursive: true); }
});

Run("Cortex-M target model, freestanding linker and image outputs", () => {
	var targetInfo = CyberTargetDataModel.Resolve(new CyberTargetOptions(Triple: "thumbv7em-none-eabi", Freestanding: true));
	Assert(targetInfo.Architecture == "arm" && targetInfo.PointerBits == 32, "thumbv7em must use ARM 32-bit data model");
	var unknown = CyberTargetDataModel.Resolve(new CyberTargetOptions(Triple: "vendor32-none-elf", Freestanding: true, Endian: "little") { PointerBitsOverride = 32 });
	Assert(unknown.PointerBits == 32, "external pointer-size override was lost");
	var dir = Path.Combine(Path.GetTempPath(), "cyber-link-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(dir);
	try {
		File.WriteAllText(Path.Combine(dir, "main.cyber"), "fn main() -> i32 { return 0; }");
		File.WriteAllText(Path.Combine(dir, "layout.ld"), "SECTIONS { .text : { *(.text*) } }");
		var file = Path.Combine(dir, "Freestanding.cyberproj");
        File.WriteAllText(file, """
            {
              "root": "main.cyber", "language": "freestanding",
              "target": {"runtime":"native", "backend":"llvm", "triple":"thumbv7em-none-eabi", "freestanding":true},
              "link": {"driver":"direct", "tool":"ld.lld", "script":"layout.ld", "entrySymbol":"Reset_Handler", "formats":["elf","bin","hex"], "mapFile":"bin/firmware.map"}
            }
            """);
		var project = CyberProjectLoader.Load(file);
		Assert(project.Target.Freestanding && project.OutputPath.EndsWith(".elf", StringComparison.Ordinal), "freestanding should default to ELF");
		Assert(project.Link.Driver == "direct" && project.Link.EntrySymbol == "Reset_Handler", "custom direct linker config lost");
		Assert(project.Link.Formats.Count == 3 && File.Exists(project.Link.Script), "firmware formats / linker script lost");
	}
	finally { Directory.Delete(dir, recursive: true); }
});

Run("external backend config resolves and validates capabilities", () => {
	var dir = Path.Combine(Path.GetTempPath(), "cyber-plugin-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(dir);
	try {
		File.WriteAllText(Path.Combine(dir, "main.cyber"), "fn main() -> i32 { return 0; }");
		var file = Path.Combine(dir, "Plugin.cyberproj");
        File.WriteAllText(file, """
            {"root":"main.cyber", "language":"freestanding",
             "target":{"runtime":"native", "backend":"vendor-dsp", "triple":"vendor32-none-elf", "pointerBits":32, "endian":"little",
               "backendPlugin":{"executable":"vendor-compiler", "supportedTriples":["vendor32-none-elf"], "supportedProfiles":["freestanding"]}}}
            """);
		var project = CyberProjectLoader.Load(file);
		Assert(project.Target.Backend == CyberBackendKind.External && project.Target.BackendId == "vendor-dsp", "external backend identity lost");
		Assert(project.Target.ExternalBackend?.Executable == "vendor-compiler", "external compiler executable lost");
		Assert(CyberTargetDataModel.PointerBits(project.Target) == 32, "custom architecture pointer width lost");
        File.WriteAllText(file, """
            {"root":"main.cyber", "language":"script",
             "target":{"runtime":"lumine", "backend":"vendor-dsp",
               "backendPlugin":{"executable":"vendor-compiler"}}}
            """);
		var rejected = false;
		try { _ = CyberProjectLoader.Load(file); }
		catch (InvalidDataException) { rejected = true; }
		Assert(rejected, "script projects must not load native external backends");
	}
	finally { Directory.Delete(dir, recursive: true); }
});

Run("--locked refuses missing lock without modifying the project", () => {
	var root = Path.Combine(Path.GetTempPath(), "cyber-frozen-lock-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(root);
	try {
		File.WriteAllText(Path.Combine(root, "main.cyber"), "fn main() -> i32 { return 0; }");
		var projectPath = Path.Combine(root, "Simple.cyberproj");
		File.WriteAllText(projectPath,
			"{\"root\":\"main.cyber\",\"target\":\"lumine\",\"language\":\"freestanding\"}");
		var project = CyberProjectLoader.Load(projectPath) with
		{ DependencyLockMode = CyberDependencyLockMode.Frozen };
		var graph = CyberSourceGraph.Load(project.RootSource, project.ProjectDirectory, project: project);
		Assert(graph.Diagnostics.Any(d => d.Message.Contains("--locked", StringComparison.Ordinal)),
			"frozen build silently accepted missing cyber.lock");
		Assert(!File.Exists(Path.Combine(root, "cyber.lock")), "frozen build wrote a lock file");
	}
	finally { Directory.Delete(root, recursive: true); }
});

Run("Git CYLIB dependency locks full commit and supports offline frozen restore", () => {
	var folder = Path.Combine(Path.GetTempPath(), "cyber-git-lock-" + Guid.NewGuid().ToString("N"));
	var priorCache = Environment.GetEnvironmentVariable("CYBER_PACKAGE_CACHE");
	Directory.CreateDirectory(folder);
	try {
		var repo = Path.Combine(folder, "upstream");
		Directory.CreateDirectory(repo);
		void Git(params string[] arguments) {
			using var process = new System.Diagnostics.Process();
			process.StartInfo.FileName = "git";
			process.StartInfo.UseShellExecute = false;
			process.StartInfo.RedirectStandardOutput = true;
			process.StartInfo.RedirectStandardError = true;
			foreach (var argument in arguments) process.StartInfo.ArgumentList.Add(argument);
			process.Start();
			var stdout = process.StandardOutput.ReadToEndAsync();
			var stderr = process.StandardError.ReadToEndAsync();
			Assert(process.WaitForExit(20_000), "Git test command timed out");
			Assert(process.ExitCode == 0, $"Git command failed: {string.Join(' ', arguments)}: {stderr.Result} {stdout.Result}");
		}
		Git("init", repo);
		File.WriteAllText(Path.Combine(repo, "math.cyber"),
			"pub fn Add(n: i32) -> i32 { return n + 1; }");
		Git("-C", repo, "add", "math.cyber");
		Git("-C", repo, "-c", "user.name=Cyber", "-c", "user.email=cyber@example.invalid", "commit", "-m", "v1");
		Environment.SetEnvironmentVariable("CYBER_PACKAGE_CACHE", Path.Combine(folder, "cache"));
		var main = Path.Combine(folder, "main.cyber");
		File.WriteAllText(main,
			"import \"math/core\" as m; fn main() -> i32 { return m.Add(3); }");
		var projectPath = Path.Combine(folder, "Git.cyberproj");
		File.WriteAllText(projectPath, System.Text.Json.JsonSerializer.Serialize(new {
			name = "Git",
			root = "main.cyber",
			language = "freestanding",
			target = "lumine",
			dependencies = new Dictionary<string, object> {
				["math/core"] = new { git = repo, @ref = "HEAD", file = "math.cyber", minVersion = "1.0.0" }
			}
		}));
		var loaded = CyberProjectLoader.Load(projectPath);
		var restore = loaded with { RestoreDependencies = true };
		CyberSourceGraph Resolve(CyberProject project) => CyberSourceGraph.Load(
			project.RootSource, project.ProjectDirectory, project: project);
		var first = Resolve(restore);
		Assert(first.Diagnostics.All(d => d.Severity != CyberDiagnosticSeverity.Error),
			string.Join("; ", first.Diagnostics.Select(d => d.Message)));
		var lockPath = Path.Combine(folder, "cyber.lock");
		var originalLock = File.ReadAllText(lockPath);
		Assert(originalLock.Contains("\"git\"", StringComparison.Ordinal)
			&& originalLock.Contains("\"commit\"", StringComparison.Ordinal)
			&& originalLock.Contains("\"sha256\"", StringComparison.Ordinal),
			"Git lock lacks provenance or integrity metadata");
		var pinned = loaded with { DependencyLockMode = CyberDependencyLockMode.Frozen, OfflineDependencies = true };
		// Make the remote deliberately unreachable without moving a Windows
		// repository that can contain locked/read-only Git object files. This
		// still proves that --offline uses the pinned, verified local cache.
		var urlHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
			System.Text.Encoding.UTF8.GetBytes(repo))).ToLowerInvariant();
		var mirror = Path.Combine(folder, "cache", "git", "repos", urlHash + ".git");
		Assert(Directory.Exists(mirror), "Git mirror missing after restore");
		Git("--git-dir=" + mirror, "remote", "set-url", "origin", Path.Combine(folder, "nonexistent-remote"));
		var offline = Resolve(pinned);
		Assert(offline.Diagnostics.All(d => d.Severity != CyberDiagnosticSeverity.Error),
			string.Join("; ", offline.Diagnostics.Select(d => d.Message)));
		Assert(File.ReadAllText(lockPath) == originalLock, "--locked must never rewrite cyber.lock");
		var artifact = offline.Libraries.Single(l => l.Manifest.Module == "math/core").Path;
		Assert(File.Exists(artifact) && !Directory.Exists(artifact),
			$"Restored Git artifact is not a regular file: '{artifact}'");
		File.WriteAllText(artifact, "tampered");
		var tampered = Resolve(pinned);
		Assert(tampered.Diagnostics.Any(d => d.Severity == CyberDiagnosticSeverity.Error),
			"modified Git CYLIB was accepted with a frozen lock");
		Assert(File.ReadAllText(lockPath) == originalLock, "failed --locked build modified lock");
	}
	finally {
		Environment.SetEnvironmentVariable("CYBER_PACKAGE_CACHE", priorCache);
		// On Windows a bare Git repository may contain read-only Git object files.
		// A teardown permission error must not hide the actual restore/assertion
		// failure (or mark a successful compiler test as failed).
		TryDeleteGitFixture(folder);
	}
});

Run("freestanding native memory primitives lower to real LLVM volatile/atomic", () => {
	var root = Path.Combine(Path.GetTempPath(), "cyber-atomic-native-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(root);
	try {
        File.WriteAllText(Path.Combine(root, "main.cyber"), """
            fn probe(p: u32*) -> u32 {
                unsafe {
                    Volatile.storeU32(p, 5u32);
                    var x: u32 = Volatile.loadU32(p);
                    Atomic.storeU32(p, x, 2i32);
                    x = Atomic.loadU32(p, 1i32);
                    x = Atomic.exchangeU32(p, x, 4i32);
                    x = Atomic.compareExchangeU32(p, x, 9u32);
                    x = Atomic.fetchAddU32(p, 1u32, 3i32);
                    x = Atomic.fetchXorU32(p, 2u32, 0i32);
                    Atomic.fence(4i32);
                    return x;
                }
            }
            fn main() -> i32 { return 0; }
            """);
		var projectFile = Path.Combine(root, "Atomics.cyberproj");
        File.WriteAllText(projectFile, """
            {"name":"Atomics","root":"main.cyber","language":"freestanding",
             "target":{"runtime":"native","backend":"llvm","freestanding":true,
                       "triple":"x86_64-unknown-none","codegen":{"noRedZone":true,"noBuiltins":true,"framePointer":true,"codeModel":"kernel","relocationModel":"static","functionSections":true,"dataSections":true}},
             "link":{"memory":{"alloc":"os_alloc","free":"os_free","copy":"os_copy","set":"os_set"}}}
            """);
		var project = CyberProjectLoader.Load(projectFile);
		Assert(project.Target.Codegen.NoRedZone && project.Target.Codegen.NoBuiltins && project.Target.Codegen.CodeModel == "kernel", "codegen options ignored");
		Assert(project.Link.Memory?.Alloc == "os_alloc" && project.Link.Memory?.Set == "os_set", "memory overrides ignored");
		var low = CyberLowCompilation.Build(project);
		Assert(low.Success && low.Module is not null, string.Join("; ", low.Diagnostics.Select(d => d.Message)));
		CyberLowVerifier.Verify(low.Module!);
		var ir = Cyber.Compiler.Backends.Llvm.LlvmBackend.Emit(project, low.Module!);
		Assert(ir.Contains("load volatile i32", StringComparison.Ordinal) && ir.Contains("store volatile i32", StringComparison.Ordinal), "volatile lost its semantics");
		Assert(ir.Contains("load atomic i32", StringComparison.Ordinal) && ir.Contains("store atomic i32", StringComparison.Ordinal), "atomic load/store missing");
		Assert(ir.Contains("atomicrmw xchg", StringComparison.Ordinal) && ir.Contains("atomicrmw add", StringComparison.Ordinal) && ir.Contains("atomicrmw xor", StringComparison.Ordinal), "atomic RMW missing");
		Assert(ir.Contains("cmpxchg ptr", StringComparison.Ordinal) && ir.Contains("fence seq_cst", StringComparison.Ordinal), "CAS/fence missing");
	}
	finally { Directory.Delete(root, recursive: true); }
});

Run("native atomics reject invalid ordering", () => {
	var root = Path.Combine(Path.GetTempPath(), "cyber-invalid-order-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(root);
	try {
		File.WriteAllText(Path.Combine(root, "main.cyber"),
			"fn probe(p: u32*) -> u32 { unsafe { return Atomic.loadU32(p, 2i32); } } fn main() -> i32 { return 0; }");
		var projectFile = Path.Combine(root, "Invalid.cyberproj");
		File.WriteAllText(projectFile,
			"{\"root\":\"main.cyber\",\"language\":\"freestanding\",\"target\":{\"runtime\":\"native\",\"backend\":\"llvm\",\"freestanding\":true}}");
		var low = CyberLowCompilation.Build(CyberProjectLoader.Load(projectFile));
		Assert(!low.Success && low.Diagnostics.Any(d => d.Message.Contains("not valid for Atomic.load", StringComparison.Ordinal)),
			"atomic load incorrectly accepted release ordering");
	}
	finally { Directory.Delete(root, recursive: true); }
});

Run("native placement and explicit CAS orders survive source to LLVM IR", () => {
	var folder = Path.Combine(Path.GetTempPath(), "cyber-native-placement-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(folder);
	try {
        File.WriteAllText(Path.Combine(folder, "main.cyber"), """
            [Section(".tdata.cyber")]
            [Align(64)]
            [ThreadLocal]
            var ticks: u32 = 1u32;

            [Section(".rodata.cyber")]
            [Align(32)]
            let frozen: u32 = 7u32;

            [Section(".text.cyber")]
            [Align(32)]
            fn probe(p: u32*) -> u32 {
                unsafe {
                    var previous = Atomic.compareExchangeU32(p, 0u32, 1u32, 3i32, 1i32);
                    ticks += 1u32;
                    return previous;
                }
            }
            """);
		var file = Path.Combine(folder, "Native.cyberproj");
        File.WriteAllText(file, """
            {"root":"main.cyber","language":"freestanding","outputType":"library",
             "target":{"runtime":"native","backend":"llvm","freestanding":true,
                       "triple":"x86_64-unknown-linux-gnu"}}
            """);
		var project = CyberProjectLoader.Load(file);
		var low = CyberLowCompilation.Build(project);
		Assert(low.Success && low.Module is not null,
			string.Join("; ", low.Diagnostics.Select(d => d.Message)));
		CyberLowVerifier.Verify(low.Module!);
		Assert(low.Module!.Globals.Length == 2 && low.Module.Globals[0].NativePlacement?.ThreadLocal == true,
			"thread-local field placement lost in Low IR");
		Assert(low.Module.Functions.Any(f => f.NativePlacement?.Section == ".text.cyber"),
			"function section lost in Low IR");
		var ir = Cyber.Compiler.Backends.Llvm.LlvmBackend.Emit(project, low.Module);
		Assert(ir.Contains("thread_local global i32 1, section \".tdata.cyber\", align 64", StringComparison.Ordinal),
			"thread-local global placement not emitted");
		Assert(ir.Contains("constant i32 7, section \".rodata.cyber\", align 32", StringComparison.Ordinal),
			"immutable global must be emitted as an LLVM constant");
		Assert(ir.Contains("section \".text.cyber\" align 32", StringComparison.Ordinal),
			"function section/alignment not emitted");
		Assert(ir.Contains("acq_rel acquire", StringComparison.Ordinal),
			"explicit CAS order pair not emitted");
		var units = Cyber.Compiler.Backends.Llvm.LlvmBackend.EmitUnits(project, low.Module);
		Assert(units.Any(u => u.LlvmIr.Contains("thread_local global i32 1", StringComparison.Ordinal)),
			"split native compilation lost TLS definition");
		var dataOnly = new CyberLowModule("data-only", [], [], [], [], CyberLowModule.NoEntryPoint,
			globals: [new CyberLowGlobal("value", "main.cyber", CyberLowValue.U64(17), true,
				new CyberNativePlacement(Alignment: 16))]);
		CyberLowVerifier.Verify(dataOnly);
		var dataUnits = Cyber.Compiler.Backends.Llvm.LlvmBackend.EmitUnits(project, dataOnly);
		Assert(dataUnits.Count == 1 && dataUnits[0].LlvmIr.Contains("global i64 17, align 16", StringComparison.Ordinal),
			"global-only library lost its native object file");
	}
	finally { Directory.Delete(folder, recursive: true); }
});

Run("source cache invalidates equal-sized edits with identical timestamps", () => {
	var folder = Path.Combine(Path.GetTempPath(), "cyber-source-cache-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(folder);
	try {
		var projectFile = Path.Combine(folder, "Cache.cyberproj");
		var sourceFile = Path.Combine(folder, "main.cyber");
        File.WriteAllText(projectFile, """
            {"root":"main.cyber","language":"freestanding","outputType":"library",
             "target":{"runtime":"native","backend":"llvm","freestanding":true}}
            """);
		// Equal byte lengths deliberately reproduce the previous test failure.
		const string first = "[ThreadLocal] fn f() -> i32 { return 1; }";
		const string second = "[Align(8)] [Align(16)] var g: i32 = 0i32;";
		Assert(System.Text.Encoding.UTF8.GetByteCount(first) == System.Text.Encoding.UTF8.GetByteCount(second),
			"source-cache regression inputs must have identical byte lengths");
		var timestamp = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
		var project = CyberProjectLoader.Load(projectFile);
		File.WriteAllText(sourceFile, first);
		File.SetLastWriteTimeUtc(sourceFile, timestamp);
		var firstResult = CyberLowCompilation.Build(project);
		Assert(firstResult.Diagnostics.Any(d => d.Message.Contains("[ThreadLocal] is valid only", StringComparison.Ordinal)),
			"first source did not produce its expected ThreadLocal diagnostic");

		File.WriteAllText(sourceFile, second);
		File.SetLastWriteTimeUtc(sourceFile, timestamp);
		var secondResult = CyberLowCompilation.Build(project);
		Assert(secondResult.Diagnostics.Any(d => d.Message.Contains("Duplicate native [Align]", StringComparison.Ordinal)),
			"stale syntax tree was reused after a same-size, same-timestamp edit: " +
			string.Join("; ", secondResult.Diagnostics.Select(d => d.Message)));
		Assert(!secondResult.Diagnostics.Any(d => d.Message.Contains("[ThreadLocal]", StringComparison.Ordinal)),
			"previous file's ThreadLocal diagnostic leaked into the updated source");
	}
	finally { Directory.Delete(folder, recursive: true); }
});

Run("native placement validates attributes and forbids silent VM fallback", () => {
	var folder = Path.Combine(Path.GetTempPath(), "cyber-placement-invalid-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(folder);
	try {
		var file = Path.Combine(folder, "Check.cyberproj");
        File.WriteAllText(file, """
            {"root":"main.cyber","language":"freestanding","outputType":"library",
             "target":{"runtime":"native","backend":"llvm","freestanding":true}}
            """);
		var samples = new[] {
			("[Align(3)] var g: i32 = 0i32;", "power of two"),
			("[Align(0)] var g: i32 = 0i32;", "power of two"),
			("[Align(4)] var g: u64 = 0u64;", "at least 8"),
			("[Section(123)] var g: i32 = 0i32;", "string literal"),
			("[ThreadLocal(1)] var g: i32 = 0i32;", "no arguments"),
			("[ThreadLocal] fn f() -> i32 { return 1; }", "only on"),
			("[Align(8)] [Align(16)] var g: i32 = 0i32;", "Duplicate native"),
			("[Section(\".data\")] const g: i32 = 0i32;", "actual module/static"),
			("[Align(8)] struct Data { var x: i32; }", "actual module/static"),
			("struct T { [Align(8)] var member: i32; }", "actual module/static")
		};
		foreach (var (source, diagnostic) in samples) {
			File.WriteAllText(Path.Combine(folder, "main.cyber"), source);
			var low = CyberLowCompilation.Build(CyberProjectLoader.Load(file));
			Assert(!low.Success && low.Diagnostics.Any(d => d.Message.Contains(diagnostic, StringComparison.OrdinalIgnoreCase)),
				$"invalid native placement accepted: {source} ({string.Join("; ", low.Diagnostics.Select(d => d.Message))})");
		}
		File.WriteAllText(file,
			"{\"root\":\"main.cyber\",\"language\":\"freestanding\",\"outputType\":\"library\",\"target\":\"lumine\"}");
		File.WriteAllText(Path.Combine(folder, "main.cyber"), "[Align(16)] var g: i32 = 1i32;");
		var vm = CyberLowCompilation.Build(CyberProjectLoader.Load(file));
		Assert(!vm.Success && vm.Diagnostics.Any(d => d.Message.Contains("requires a native LLVM target", StringComparison.Ordinal)),
			"VM backend silently ignored a native-only storage attribute");
	}
	finally { Directory.Delete(folder, recursive: true); }
});

Run("compare-exchange memory ordering validates frontend and Low IR", () => {
	Assert(CyberLowVerifier.IsValidCompareExchangeOrders(4, 4), "seq_cst CAS rejected");
	Assert(CyberLowVerifier.DecodeCompareExchangeOrders(
		new CyberLowInstruction(CyberLowOp.AtomicCompareExchange, 3, 0, 1, 2)) == (4, 4),
		"legacy CAS instruction lost seq_cst semantics");
	Assert(CyberLowVerifier.IsValidCompareExchangeOrders(3, 1), "acq_rel/acquire CAS rejected");
	Assert(CyberLowVerifier.IsValidCompareExchangeOrders(2, 0), "release/relaxed CAS rejected");
	Assert(!CyberLowVerifier.IsValidCompareExchangeOrders(1, 4), "failure order stronger than success accepted");
	Assert(!CyberLowVerifier.IsValidCompareExchangeOrders(4, 2), "failure release ordering accepted");
	var bad = new CyberLowFunction("bad", CyberLowType.I32, [CyberLowType.Ptr, CyberLowType.I32, CyberLowType.I32],
		[CyberLowType.Ptr, CyberLowType.I32, CyberLowType.I32, CyberLowType.I32],
		[CyberLowInstruction.AtomicCompareExchange(3, 0, 1, 2, 1, 4), CyberLowInstruction.Return(3)]);
	var module = new CyberLowModule("bad-cas", [], [], [], [bad], CyberLowModule.NoEntryPoint);
	var failed = false;
	try { CyberLowVerifier.Verify(module); }
	catch (InvalidOperationException) { failed = true; }
	Assert(failed, "Low IR verifier accepted invalid CAS order pair");

	var folder = Path.Combine(Path.GetTempPath(), "cyber-cas-invalid-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(folder);
	try {
		var file = Path.Combine(folder, "Cas.cyberproj");
        File.WriteAllText(file, """
            {"root":"main.cyber","outputType":"library","language":"freestanding",
             "target":{"runtime":"native","backend":"llvm","freestanding":true}}
            """);
		File.WriteAllText(Path.Combine(folder, "main.cyber"),
			"fn f(p: u32*) -> u32 { unsafe { return Atomic.compareExchangeU32(p, 0u32, 1u32, 1i32, 4i32); } }");
		var invalid = CyberLowCompilation.Build(CyberProjectLoader.Load(file));
		Assert(!invalid.Success && invalid.Diagnostics.Any(d => d.Message.Contains("stronger than", StringComparison.Ordinal)),
			"frontend accepted inconsistent CAS orders");
	}
	finally { Directory.Delete(folder, recursive: true); }
});

Run("freestanding memory hooks replace libc for automatic allocation and block memory ops", () => {
	var root = Path.Combine(Path.GetTempPath(), "cyber-runtime-hooks-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(root);
	try {
		File.WriteAllText(Path.Combine(root, "main.cyber"), "fn main() -> i32 { return 0; }");
		var projectFile = Path.Combine(root, "Hooks.cyberproj");
        File.WriteAllText(projectFile, """
            {"root":"main.cyber","language":"freestanding","outputType":"library",
             "target":{"runtime":"native","backend":"llvm","freestanding":true,"triple":"x86_64-unknown-none"},
             "link":{"memory":{"alloc":"os_alloc","free":"os_free","copy":"os_copy","set":"os_set"}}}
            """);
		var project = CyberProjectLoader.Load(projectFile);
		var fn = new CyberLowFunction("do_memory", CyberLowType.Void, [],
			[CyberLowType.Usize, CyberLowType.Ptr, CyberLowType.I32],
			[CyberLowInstruction.Const(0, 0), CyberLowInstruction.Alloc(1, 0),
			 CyberLowInstruction.Const(2, 1), CyberLowInstruction.MemSet(1, 2, 0),
			 CyberLowInstruction.MemCopy(1, 1, 0), CyberLowInstruction.Free(1),
			 CyberLowInstruction.Return()]);
		var module = new CyberLowModule("hooks", [CyberLowValue.Usize(16), CyberLowValue.I32(0)], [], [], [fn], CyberLowModule.NoEntryPoint);
		CyberLowVerifier.Verify(module);
		var ir = Cyber.Compiler.Backends.Llvm.LlvmBackend.Emit(project, module);
		foreach (var symbol in new[] { "os_alloc", "os_free", "os_copy", "os_set" })
			Assert(ir.Contains("\"" + symbol + "\"", StringComparison.Ordinal), $"missing {symbol} runtime hook");
		Assert(!ir.Contains("@malloc(", StringComparison.Ordinal) && !ir.Contains("@memcpy(", StringComparison.Ordinal), "implicit libc linkage was generated");
	}
	finally { Directory.Delete(root, recursive: true); }
});

Run("Low IR rejects invalid atomic type/order independently of frontend", () => {
	var fn = new CyberLowFunction("bad", CyberLowType.Void, [CyberLowType.Ptr],
		[CyberLowType.Ptr, CyberLowType.U32],
		[CyberLowInstruction.AtomicLoad(1, 0, 2), CyberLowInstruction.Return()]);
	var module = new CyberLowModule("invalid-atomic", [], [], [], [fn], CyberLowModule.NoEntryPoint);
	var rejected = false;
	try { CyberLowVerifier.Verify(module); }
	catch (InvalidOperationException) { rejected = true; }
	Assert(rejected, "Low IR allowed a release-only atomic load");
});

// P0: module-scoped aggregate globals, byte exact storage, and C ABI packing.
Run("P0 fixed global array initializes and persists through Lumine v1", () => {
	var dir = Path.Combine(Path.GetTempPath(), "cyber-p0-array-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(dir);
	try {
        File.WriteAllText(Path.Combine(dir, "main.cyber"), """
            var samples: i32[3] = [2, 4, 6];
            fn main() -> i32 {
                samples[1] = samples[1] + 5i32;
                return samples[1];
            }
            """);
		var file = Path.Combine(dir, "Array.cyberproj");
        File.WriteAllText(file, """
            {"root":"main.cyber","outputType":"exe","language":"freestanding","target":"lumine"}
            """);
		var project = CyberProjectLoader.Load(file);
		var low = CyberLowCompilation.Build(project);
		Assert(low.Success && low.Module is not null,
			string.Join("; ", low.Diagnostics.Select(d => d.Message)));
		Assert(low.Module!.Globals.Length == 1 && low.Module.Globals[0].StorageBytes == 12
			&& low.Module.Globals[0].StorageAlignment == 4 && low.Module.Globals[0].InitialBytes is { Length: 12 },
			"fixed global array did not receive a correctly sized raw initializer");
		var compiled = CyberCompilation.Build(project);
		Assert(compiled.Success && compiled.Assembly is not null,
			string.Join("; ", compiled.Diagnostics.Select(d => d.Message)));
		using var stream = new MemoryStream();
		LumineAssemblyFormat.Write(stream, compiled.Assembly!);
		stream.Position = 0;
		var restored = LumineAssemblyFormat.Read(stream);
		Assert(restored.Globals.Length == 1 && restored.Globals[0].StorageBytes == 12,
			"Lumine assembly v6 raw global storage was not serialized");
		using var vm = new LumineVm(restored);
		Assert(vm.Run().AsI64() == 9 && vm.Run().AsI64() == 14,
			"fixed global array contents were lost or not persistent");
	}
	finally { Directory.Delete(dir, recursive: true); }
});

Run("P0 C ABI packing is reflected and a global has correct field offsets", () => {
	var dir = Path.Combine(Path.GetTempPath(), "cyber-p0-packed-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(dir);
	try {
        File.WriteAllText(Path.Combine(dir, "main.cyber"), """
            [Layout(.C)] [Packed]
            struct Packet { var tag: u8; var count: u32; }
            var packet: Packet;
            fn main() -> i32 {
                packet.count = 31u32;
                return packet.count as i32;
            }
            """);
		var file = Path.Combine(dir, "Packet.cyberproj");
        File.WriteAllText(file, """
            {"root":"main.cyber","outputType":"exe","language":"freestanding","target":"lumine"}
            """);
		var project = CyberProjectLoader.Load(file);
		var layouts = CyberLowCompilation.AnalyzeTypeLayouts(project);
		Assert(layouts.Success, string.Join("; ", layouts.Diagnostics.Select(d => d.Message)));
		Assert(layouts.Layouts.Count(l => l.Name == "Packet") == 1,
			"[Layout(.C)] struct must not also be registered as a regular Cyber struct");
		var packed = layouts.Layouts.Single(l => l.Name == "Packet" && l.Kind == CyberTypeLayoutKind.CStruct);
		Assert(packed.Size == 5 && packed.Alignment == 1 && packed.Fields.Single(f => f.Name == "count").Offset == 1,
			"packed C structure must have size 5 and count offset 1");
		var compiled = CyberCompilation.Build(project);
		Assert(compiled.Success && compiled.Assembly is not null,
			string.Join("; ", compiled.Diagnostics.Select(d => d.Message)));
		using var vm = new LumineVm(compiled.Assembly!);
		Assert(vm.Run().AsI64() == 31, "packed C global field was not stored at the correct address");
	}
	finally { Directory.Delete(dir, recursive: true); }
});

Run("P0 native aggregate globals emit bytes and true aggregate alignment", () => {
	var dir = Path.Combine(Path.GetTempPath(), "cyber-p0-native-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(dir);
	try {
        File.WriteAllText(Path.Combine(dir, "main.cyber"), """
            [Layout(.C)] [Pack(2)] [Align(16)]
            struct Block { var marker: u8; var data: u32; }
            var state: Block;
            var bytes: u16[3] = [1u16, 2u16, 3u16];
            fn peek() -> u32 { return state.data; }
            """);
		var file = Path.Combine(dir, "Native.cyberproj");
        File.WriteAllText(file, """
            {"root":"main.cyber","outputType":"library","language":"freestanding",
             "target":{"runtime":"native","backend":"llvm","triple":"x86_64-unknown-linux-gnu"}}
            """);
		var project = CyberProjectLoader.Load(file);
		var layouts = CyberLowCompilation.AnalyzeTypeLayouts(project);
		Assert(layouts.Success, string.Join("; ", layouts.Diagnostics.Select(d => d.Message)));
		Assert(layouts.Layouts.Count(l => l.Name == "Block") == 1,
			"[Layout(.C)] struct must have exactly one authoritative physical layout");
		var block = layouts.Layouts.Single(l => l.Name == "Block" && l.Kind == CyberTypeLayoutKind.CStruct);
		Assert(block.Size == 16 && block.Alignment == 16 && block.Fields.Single(f => f.Name == "data").Offset == 2,
			"[Pack(2)] and [Align(16)] changed C aggregate ABI unexpectedly");
		var low = CyberLowCompilation.Build(project);
		Assert(low.Success && low.Module is not null,
			string.Join("; ", low.Diagnostics.Select(d => d.Message)));
		var ir = Cyber.Compiler.Backends.Llvm.LlvmBackend.Emit(project, low.Module!);
		Assert(ir.Contains("global [16 x i8] zeroinitializer, align 16", StringComparison.Ordinal),
			"zero-initialized C aggregate storage has incorrect alignment");
		Assert(ir.Contains("global [6 x i8] c\"\\01\\00\\02\\00\\03\\00\", align 2", StringComparison.Ordinal),
			"fixed numeric array initializer byte order or ABI is wrong");
		Assert(ir.Contains("align 1", StringComparison.Ordinal),
			"raw packed-field loads must not assume natural alignment");
	}
	finally { Directory.Delete(dir, recursive: true); }
});

Run("P0 duplicate global names are owned by source modules", () => {
	var dir = Path.Combine(Path.GetTempPath(), "cyber-p0-module-global-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(dir);
	try {
        File.WriteAllText(Path.Combine(dir, "main.cyber"), """
            import "./first" as a;
            import "./second" as b;
            fn main() -> i32 { a.number += 1i32; return a.number + b.number; }
            """);
		File.WriteAllText(Path.Combine(dir, "first.cyber"), "pub var number: i32 = 2i32;");
		File.WriteAllText(Path.Combine(dir, "second.cyber"), "pub var number: i32 = 20i32;");
		var file = Path.Combine(dir, "Modules.cyberproj");
        File.WriteAllText(file, """
            {"root":"main.cyber","outputType":"exe","language":"freestanding","target":"lumine"}
            """);
		var project = CyberProjectLoader.Load(file);
		var compiled = CyberCompilation.Build(project);
		Assert(compiled.Success && compiled.Assembly is not null,
			string.Join("; ", compiled.Diagnostics.Select(d => d.Message)));
		Assert(compiled.Assembly!.Globals.Length == 2
			&& compiled.Assembly.Globals[0].Name != compiled.Assembly.Globals[1].Name,
			"module names with the same spelling must have distinct Low IR/VM identities");
		using var vm = new LumineVm(compiled.Assembly!);
		Assert(vm.Run().AsI64() == 23, "module alias bound the wrong global storage");
	}
	finally { Directory.Delete(dir, recursive: true); }
});

Run("P0 readonly aggregates and invalid packing fail early", () => {
	var dir = Path.Combine(Path.GetTempPath(), "cyber-p0-invalid-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(dir);
	try {
		var file = Path.Combine(dir, "Invalid.cyberproj");
        File.WriteAllText(file, """
            {"root":"main.cyber","outputType":"exe","language":"freestanding","target":"lumine"}
            """);
		foreach (var source in new[] {
			"let array: i32[2] = [1i32, 2i32]; fn main() -> i32 { array[0] = 2i32; return 0; }",
			"[Layout(.C)] [Pack(3)] struct Bad { var field: i32; } fn main() -> i32 { return 0; }",
			"var array: i32[0]; fn main() -> i32 { return 0; }",
			"[Packed] struct Bad { var field: u8; } fn main() -> i32 { return 0; }",
			"[Layout(.C)] [Pack(2)] [Packed] struct Bad { var field: i32; } fn main() -> i32 { return 0; }",
			"[Layout(.C)] [ThreadLocal] struct Bad { var field: i32; } fn main() -> i32 { return 0; }",
			"[Packed] var value: i32 = 0i32; fn main() -> i32 { return value; }",
			"[Layout(.C)] struct Bad<T> { var field: T; } fn main() -> i32 { return 0; }"
		}) {
			File.WriteAllText(Path.Combine(dir, "main.cyber"), source);
			var low = CyberLowCompilation.Build(CyberProjectLoader.Load(file));
			Assert(!low.Success, "P0 invalid declaration was accepted: " + source);
		}
	}
	finally { Directory.Delete(dir, recursive: true); }
});

Run("P0 verifier rejects invalid aggregate memory declarations", () => {
	foreach (var global in new[] {
		new CyberLowGlobal("bad", "main.cyber", CyberLowValue.Ptr(0), true, StorageBytes: -1),
		new CyberLowGlobal("bad", "main.cyber", CyberLowValue.Ptr(0), true, StorageBytes: 4, InitialBytes: new byte[3]),
		new CyberLowGlobal("bad", "main.cyber", CyberLowValue.Ptr(0), true, StorageBytes: 4, StorageAlignment: 3)
	}) {
		var invalid = new CyberLowModule("invalid-storage", [], [], [], [], CyberLowModule.NoEntryPoint,
			globals: [global]);
		var rejected = false;
		try { CyberLowVerifier.Verify(invalid); }
		catch (InvalidOperationException) { rejected = true; }
		Assert(rejected, "invalid aggregate Low IR passed structural validation");
	}
});

// Context-sensitive numeric typing and lexical checked arithmetic.
Run("numeric defaults, context and checked/unchecked parse", () => {
	var tokens = new Lexer("2 2.0 2.0f 2f 2i32").Lex()
		.Where(t => t.Kind == SyntaxKind.NumberToken).ToArray();
	Assert(tokens.Length == 5 && tokens[0].Value is ulong &&
		tokens[1].Value is double && tokens[2].Value is double, "numeric defaults were lexed incorrectly");
	var tree = SyntaxTree.Parse("fn main() -> i32 { var x: i8 = 2; checked { x += 1; } unchecked { x += 2; } return checked(x + 1) as i32; }");
	Assert(tree.Diagnostics.Count == 0, string.Join("; ", tree.Diagnostics.Select(d => d.Message)));
	var body = tree.Root.Members.OfType<FunctionDeclarationSyntax>().Single().Body!;
	Assert(body.Statements.OfType<OverflowModeStatementSyntax>().Count() == 2,
		"lexical overflow modes were not parsed");
});

Run("numeric interprocedural intervals preserve safe call sites", () => {
	var dir = Path.Combine(Path.GetTempPath(), "cyber-numeric-safe-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(dir);
	try {
        File.WriteAllText(Path.Combine(dir, "main.cyber"), """
            fn bump(x: i8) -> i8 { return x + 1; }
            fn main() -> i32 {
                var x: i8 = 127;
                x -= 2;
                let result: i8 = bump(x);
                return result as i32;
            }
            """);
		var file = Path.Combine(dir, "Numeric.cyberproj");
        File.WriteAllText(file, """
            {"root":"main.cyber","outputType":"exe","language":"freestanding","target":"lumine"}
            """);
		var project = CyberProjectLoader.Load(file);
		var low = CyberLowCompilation.Build(project);
		Assert(low.Success, string.Join("; ", low.Diagnostics.Select(d => d.Message)));
		Assert(!low.Diagnostics.Any(d => d.Code == "CY2201"),
			"safe arithmetic crossing a function boundary must not warn: " +
			string.Join("; ", low.Diagnostics.Select(d => d.Message)));
		var compiled = CyberCompilation.Build(project);
		Assert(compiled.Success && compiled.Assembly is not null,
			string.Join("; ", compiled.Diagnostics.Select(d => d.Message)));
		using var vm = new LumineVm(compiled.Assembly!);
		Assert(vm.Run().AsI64() == 126, "safe contextual arithmetic returned an unexpected result");
	}
	finally { Directory.Delete(dir, recursive: true); }
});

Run("numeric possible overflow is warned at callee when callsite is unsafe", () => {
	var dir = Path.Combine(Path.GetTempPath(), "cyber-numeric-warning-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(dir);
	try {
        File.WriteAllText(Path.Combine(dir, "main.cyber"), """
            fn bump(x: i8) -> i8 { return x + 1; }
            fn main() -> i32 { let value: i8 = 127; return bump(value) as i32; }
            """);
		var file = Path.Combine(dir, "Numeric.cyberproj");
        File.WriteAllText(file, """
            {"root":"main.cyber","outputType":"exe","language":"freestanding","target":"lumine"}
            """);
		var low = CyberLowCompilation.Build(CyberProjectLoader.Load(file));
		Assert(low.Success, string.Join("; ", low.Diagnostics.Select(d => d.Message)));
		Assert(low.Diagnostics.Any(d => d.Code == "CY2201" && d.Severity == CyberDiagnosticSeverity.Warning),
			"potential overflow in the callee was not reported");
	}
	finally { Directory.Delete(dir, recursive: true); }
});

Run("checked arithmetic traps while unchecked explicitly wraps", () => {
	var dir = Path.Combine(Path.GetTempPath(), "cyber-numeric-runtime-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(dir);
	try {
		var file = Path.Combine(dir, "Numeric.cyberproj");
        File.WriteAllText(file, """
            {"root":"main.cyber","outputType":"exe","language":"freestanding","target":"lumine"}
            """);
		foreach (var (arithmetic, shouldTrap, expectedWarnings) in new (string, bool, bool)[] {
			("unchecked { x += 1; }", false, false),
			("checked { x += 1; }", true, true),
			("x = checked(x + 1);", true, true),
			("unchecked { x = x * 2; }", false, false),
			("checked { x = x * 2; }", true, true)
		}) {
			File.WriteAllText(Path.Combine(dir, "main.cyber"),
				"fn main() -> i32 { var x: i8 = 127; " + arithmetic + " return x as i32; }");
			var project = CyberProjectLoader.Load(file);
			var low = CyberLowCompilation.Build(project);
			Assert(low.Success, string.Join("; ", low.Diagnostics.Select(d => d.Message)));
			Assert(low.Diagnostics.Any(d => d.Code == "CY2201") == expectedWarnings,
				"incorrect overflow diagnostic for " + arithmetic);
			var compiled = CyberCompilation.Build(project);
			Assert(compiled.Success && compiled.Assembly is not null,
				string.Join("; ", compiled.Diagnostics.Select(d => d.Message)));
			using var vm = new LumineVm(compiled.Assembly!);
			var trapped = false;
			long actual = 0;
			try { actual = vm.Run().AsI64(); }
			catch (LumineTrap) { trapped = true; }
			Assert(trapped == shouldTrap, "incorrect runtime checked mode for " + arithmetic);
			if (!shouldTrap)
				Assert(actual == (arithmetic.Contains('*') ? -2 : -128),
					"unchecked operation did not wrap in LumineVM");
		}
	}
	finally { Directory.Delete(dir, recursive: true); }
});

Run("checked and unchecked compile-time constant expressions", () => {
	var dir = Path.Combine(Path.GetTempPath(), "cyber-numeric-const-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(dir);
	try {
		var file = Path.Combine(dir, "Numeric.cyberproj");
        File.WriteAllText(file, """
            {"root":"main.cyber","outputType":"exe","language":"freestanding","target":"lumine"}
            """);
		File.WriteAllText(Path.Combine(dir, "main.cyber"),
			"var number: i8 = unchecked(120 + 20); fn main() -> i32 { return number as i32; }");
		var low = CyberLowCompilation.Build(CyberProjectLoader.Load(file));
		Assert(low.Success && !low.Diagnostics.Any(d => d.Code == "CY2201"),
			string.Join("; ", low.Diagnostics.Select(d => d.Message)));
		File.WriteAllText(Path.Combine(dir, "main.cyber"),
			"var number: i8 = checked(120 + 20); fn main() -> i32 { return number as i32; }");
		var invalid = CyberLowCompilation.Build(CyberProjectLoader.Load(file));
		Assert(!invalid.Success && invalid.Diagnostics.Any(d => d.Message.Contains("checked compile-time arithmetic overflow")),
			"checked constant overflow was accepted");
		File.WriteAllText(Path.Combine(dir, "main.cyber"),
			"const baseValue: i8 = 120; var number: i8 = checked(baseValue + 20); fn main() -> i32 { return number as i32; }");
		var named = CyberLowCompilation.Build(CyberProjectLoader.Load(file));
		Assert(!named.Success && named.Diagnostics.Any(d => d.Message.Contains("checked compile-time arithmetic overflow")),
			"checked arithmetic with a named const should reject overflow");
	}
	finally { Directory.Delete(dir, recursive: true); }
});

Run("P1 target layout queries and bounded pure functions evaluate as constants", () => {
	var dir = Path.Combine(Path.GetTempPath(), "cyber-p1-const-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(dir);
	try {
		var file = Path.Combine(dir, "Main.cyberproj");
        File.WriteAllText(file, """
            {"root":"main.cyber","outputType":"exe","language":"freestanding","target":"lumine"}
            """);
        File.WriteAllText(Path.Combine(dir, "main.cyber"), """
            [Layout(.C)] [Packed]
            struct Packet { var tag: u8; var count: u32; }

            pure fn sumTo(n: i32) -> i32 {
                var sum: i32 = 0;
                var i: i32 = 0;
                while (i < n) {
                    sum += i;
                    i += 1;
                }
                return sum;
            }
            const packetBytes: usize = sizeof(Packet);
            const packetAlign: usize = alignof(Packet);
            const countOffset: usize = offsetof(Packet, "count");
            const width: usize = sizeof<u16>();
            const computed: i32 = sumTo(4);
            var buffer: u8[packetBytes + countOffset];
            fn main() -> i32 {
                return computed + packetBytes as i32 + countOffset as i32
                    + packetAlign as i32 + width as i32;
            }
            """);
		var project = CyberProjectLoader.Load(file);
		var built = CyberLowCompilation.Build(project);
		Assert(built.Success, string.Join("; ", built.Diagnostics.Select(d => d.Message)));
		Assert(built.Module is not null && built.Module.Globals.Any(g => g.StorageBytes == 6),
			"C aggregate array length did not fold constants");
		var compiled = CyberCompilation.Build(project);
		Assert(compiled.Success && compiled.Assembly is not null,
			string.Join("; ", compiled.Diagnostics.Select(d => d.Message)));
		using var vm = new LumineVm(compiled.Assembly!);
		Assert(vm.Run().AsI64() == 15, "CTFE or target ABI query generated an incorrect value");
	}
	finally { Directory.Delete(dir, recursive: true); }
});

Run("P1 constant interpreter rejects impure code and unbounded recursion", () => {
	var dir = Path.Combine(Path.GetTempPath(), "cyber-p1-reject-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(dir);
	try {
		var file = Path.Combine(dir, "Main.cyberproj");
        File.WriteAllText(file, """
            {"root":"main.cyber","outputType":"exe","language":"freestanding","target":"lumine"}
            """);
		foreach (var (code, message) in new[] {
			("fn effect() -> i32 { return 2; } const c: i32 = effect();", "requires a non-generic"),
			("pure fn recurse(n: i32) -> i32 { return recurse(n); } const c: i32 = recurse(1);", "depth exceeded"),
			("pure fn unsafeBody() -> i32 { unsafe { return 9; } } const c: i32 = unsafeBody();", "not permitted during compile-time")
		}) {
			File.WriteAllText(Path.Combine(dir, "main.cyber"), code + " fn main() -> i32 { return 0; }");
			var low = CyberLowCompilation.Build(CyberProjectLoader.Load(file));
			Assert(!low.Success && low.Diagnostics.Any(d => d.Message.Contains(message, StringComparison.Ordinal)),
				"illegal compile-time operation was accepted: " + code);
		}
	}
	finally { Directory.Delete(dir, recursive: true); }
});

Run("P1 typed volatile and atomic operations preserve native LLVM semantics", () => {
	var dir = Path.Combine(Path.GetTempPath(), "cyber-p1-atomic-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(dir);
	try {
        File.WriteAllText(Path.Combine(dir, "main.cyber"), """
            fn probe(p: u32*) -> u32 {
                unsafe {
                    Volatile.store<u32>(p, 3);
                    var x = Volatile.load<u32>(p);
                    Atomic.store(p, x, 2);
                    x = Atomic.load(p, 1);
                    x = Atomic.fetchAdd<u32>(p, 1, 4);
                    return Atomic.compareExchange<u32>(p, x, 9, 3, 1);
                }
            }
            """);
		var file = Path.Combine(dir, "Main.cyberproj");
        File.WriteAllText(file, """
            {"root":"main.cyber","outputType":"library","language":"freestanding",
             "target":{"runtime":"native","backend":"llvm","freestanding":true,
                       "triple":"x86_64-unknown-linux-gnu"}}
            """);
		var project = CyberProjectLoader.Load(file);
		var low = CyberLowCompilation.Build(project);
		Assert(low.Success && low.Module is not null,
			string.Join("; ", low.Diagnostics.Select(d => d.Message)));
		var llvm = Cyber.Compiler.Backends.Llvm.LlvmBackend.Emit(project, low.Module!);
		Assert(llvm.Contains("load volatile i32", StringComparison.Ordinal)
			   && llvm.Contains("atomicrmw add", StringComparison.Ordinal)
			   && llvm.Contains("cmpxchg ptr", StringComparison.Ordinal),
			"generic or inferred memory primitive was not lowered to LLVM");

		File.WriteAllText(Path.Combine(dir, "main.cyber"),
			"fn probe(p: u32*) -> u32 { unsafe { return Atomic.load<f32>(p, 1); } }");
		var invalid = CyberLowCompilation.Build(CyberProjectLoader.Load(file));
		Assert(!invalid.Success, "atomic floating-point access with mismatched pointer was accepted");
	}
	finally { Directory.Delete(dir, recursive: true); }
});


Run("diagnostics: malformed types recover without throwing or invalid spans", () => {
	// Inputs captured verbatim from the failed 2.1 diagnostic corpus.
	var broken = new[] {
		"fn main( -> i32 { let x: = ; return x + ; }",
		"fn main( -> i32 { return 0; }",
		"fn main() -> { return 0; }",
		"fn main() -> i32 { var x: = 2; return 0; }",
		"fn main() -> i32 { return new ; }",
		"fn main() -> i32 { let value: (i32, = 0; return 0; }",
		"fn main( -> i32 { var x: i32 = 123; if (x > 0) { x -= 2; } return x; }",
		"fn main() ->  { var x: i32 = 123; if (x > 0) { x -= 2; } return x; }"
	};
	foreach (var source in broken) {
		// A malformed fragment must not crash the parser or create out-of-source
		// spans, even when multiple tokens in a row are synthetic.
		var tree = SyntaxTree.Parse(source);
		Assert(tree.Diagnostics.Count > 0, "malformed syntax was accepted: " + source);
		Assert(tree.Root.Span.Start >= 0 && tree.Root.Span.End <= source.Length,
			"root span escaped source: " + source);
		foreach (var diagnostic in tree.Diagnostics)
			Assert(diagnostic.Span.Start >= 0 && diagnostic.Span.Length >= 0
				&& diagnostic.Span.End <= source.Length,
				"invalid parser diagnostic span on: " + source);
	}
});

Run("numeric flow retains callee ranges through casts", () => {
	var dir = Path.Combine(Path.GetTempPath(), "cyber-callee-flow-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(dir);
	try {
		var file = Path.Combine(dir, "Flow.cyberproj");
        File.WriteAllText(file, """
            {"root":"main.cyber","outputType":"exe","language":"freestanding","target":"lumine"}
            """);
		const string bump = "fn bump(x: i8) -> i8 { return x + 1; } ";
		File.WriteAllText(Path.Combine(dir, "main.cyber"), bump +
			"fn main() -> i32 { var x: i8 = 127; x -= 2; return bump(x) as i32; }");
		var safe = CyberLowCompilation.Build(CyberProjectLoader.Load(file));
		Assert(safe.Success, string.Join("; ", safe.Diagnostics.Select(d => d.Message)));
		Assert(!safe.Diagnostics.Any(d => d.Code == "CY2201"),
			"false overflow warning after call argument was narrowed to 125");
		File.WriteAllText(Path.Combine(dir, "main.cyber"), bump +
			"fn main() -> i32 { var x: i8 = 127; return bump(x) as i32; }");
		var unsafeCall = CyberLowCompilation.Build(CyberProjectLoader.Load(file));
		Assert(unsafeCall.Success, string.Join("; ", unsafeCall.Diagnostics.Select(d => d.Message)));
		Assert(unsafeCall.Diagnostics.Any(d => d.Code == "CY2201"),
			"possible overflow at an unsafe call-site was hidden");
	}
	finally { Directory.Delete(dir, recursive: true); }
});

Run("VM numeric narrowing matches LLVM and checked casts trap", () => {
	var dir = Path.Combine(Path.GetTempPath(), "cyber-cast-parity-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(dir);
	try {
		var file = Path.Combine(dir, "Cast.cyberproj");
        File.WriteAllText(file, """
            {"root":"main.cyber","outputType":"exe","language":"freestanding","target":"lumine"}
            """);
		foreach (var (expression, expected, trap) in new (string, long, bool)[] {
			("2147483648i64 as i32", -2147483648L, false),
			("2147483648i64 as~ i32", -2147483648L, false),
			("9007199254740993i64 as i32", 1L, false),
			("2147483648i64 as! i32", 0L, true)
		}) {
			File.WriteAllText(Path.Combine(dir, "main.cyber"),
				"fn main() -> i32 { return " + expression + "; }");
			var compiled = CyberCompilation.Build(CyberProjectLoader.Load(file));
			Assert(compiled.Success && compiled.Assembly is not null,
				expression + ": " + string.Join("; ", compiled.Diagnostics.Select(d => d.Message)));
			using var vm = new LumineVm(compiled.Assembly!);
			var trapped = false;
			long actual = 0;
			try { actual = vm.Run().AsI64(); }
			catch (LumineTrap) { trapped = true; }
			Assert(trapped == trap, expression + ": incorrect checked-cast trap status");
			if (!trap) Assert(actual == expected,
				expression + $": expected {expected}, got {actual}");
		}
	}
	finally { Directory.Delete(dir, recursive: true); }
});

Run("VM recursive bytecode reports a trap before host stack overflow", () => {
	var dir = Path.Combine(Path.GetTempPath(), "cyber-recursion-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(dir);
	try {
		File.WriteAllText(Path.Combine(dir, "main.cyber"),
			"fn f() -> i32 { return f(); } fn main() -> i32 { return f(); }");
		var file = Path.Combine(dir, "Recursive.cyberproj");
        File.WriteAllText(file, """
            {"root":"main.cyber","outputType":"exe","language":"freestanding","target":"lumine"}
            """);
		var compiled = CyberCompilation.Build(CyberProjectLoader.Load(file));
		Assert(compiled.Success && compiled.Assembly is not null,
			string.Join("; ", compiled.Diagnostics.Select(d => d.Message)));
		using var vm = new LumineVm(compiled.Assembly!);
		// Even a misconfigured embedding must not bypass the safe host-stack cap.
		vm.MaxCallDepth = 4096;
		Assert(vm.MaxCallDepth == LumineVm.MaximumSafeCallDepth, "depth limit was not clamped");
		var trapped = false;
		try { vm.Run(); }
		catch (LumineTrap ex) when (ex.Message.Contains("call depth", StringComparison.OrdinalIgnoreCase)) {
			trapped = true;
		}
		Assert(trapped, "unbounded recursive calls did not yield a controlled LumineTrap");
	}
	finally { Directory.Delete(dir, recursive: true); }
});

if (failures.Count != 0) {
	Console.Error.WriteLine(string.Join(Environment.NewLine, failures));
	return 1;
}
Console.WriteLine("Cyber.Compiler smoke tests: PASS");
return 0;

void Run(string name, Action action) {
	if ((localStorageOnly || cryptoLoweringOnly || staticAliasesOnly || stdlibContractsOnly || expressionTypesOnly)
		&& !(localStorageOnly && name.StartsWith("local storage:", StringComparison.Ordinal))
		&& !(cryptoLoweringOnly && name.StartsWith("crypto lowering:", StringComparison.Ordinal))
		&& !(staticAliasesOnly && name.StartsWith("static aliases:", StringComparison.Ordinal))
		&& !(stdlibContractsOnly && name.StartsWith("stdlib contracts:", StringComparison.Ordinal))
		&& !(expressionTypesOnly && name.StartsWith("expression types:", StringComparison.Ordinal))) return;
	try { action(); if (localStorageOnly || cryptoLoweringOnly || staticAliasesOnly || stdlibContractsOnly || expressionTypesOnly) Console.WriteLine($"PASS {name}"); }
	catch (Exception ex) { failures.Add($"FAIL {name}: {ex}"); }
}
static void RunStdlibContractFixture(string fixture, string[] modules) {
	var dir = Path.Combine(Path.GetTempPath(), "cyber-stdlib-contract-" + Guid.NewGuid().ToString("N"));
	Directory.CreateDirectory(dir);
	var previousStdlib = Environment.GetEnvironmentVariable("CYBER_STDLIB");
	try {
		Environment.SetEnvironmentVariable("CYBER_STDLIB", dir);
		foreach (var module in modules) PackAliasFixtureStdlib(dir, module);
		var source = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
			"..", "..", "..", "Fixtures", fixture + ".cyber"));
		Assert(File.Exists(source), $"Missing stdlib contract fixture: {source}");
		File.Copy(source, Path.Combine(dir, "main.cyber"));
		var projectPath = Path.Combine(dir, "Contract.cyberproj");
        File.WriteAllText(projectPath, """
            {"root":"main.cyber","outputType":"exe","language":"script","target":"lumine"}
            """);
		var project = CyberProjectLoader.Load(projectPath) with { IsStandardLibraryBuild = true };
		var built = CyberCompilation.Build(project);
		Assert(built.Success && built.Assembly is not null, fixture + " compilation failed: " +
			string.Join(Environment.NewLine, built.Diagnostics.Select(d => CyberDiagnosticFormatter.Format(d, includeSourceExcerpt: true))));
		using var vm = new LumineVm(built.Assembly!);
		var result = vm.Run().AsI64();
		Assert(result == 0, $"{fixture}: failed case {result}");
	}
	finally {
		Environment.SetEnvironmentVariable("CYBER_STDLIB", previousStdlib);
		Directory.Delete(dir, recursive: true);
	}
}

static void PackAliasFixtureStdlib(string stage, string module) {
	// The test executable lives under tests/<project>/bin/<configuration>/net10.0.
	var source = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
		"..", "..", "..", "..", "..", "stdlib", "src", module + ".cyber"));
	Assert(File.Exists(source), $"Missing stdlib fixture source: {source}. Run the tests from the source checkout.");
	var destination = Path.Combine(stage, module + ".cylib");
	CyberLibraryPacker.PackSource("std/" + module, source, destination,
		version: CyberStandardLibrary.MinimumCompatibleModuleVersion);
	var library = CyberCompiledLibrary.Load(destination);
	Assert(library.Manifest.FormatVersion == 1 && library.HasPortableIr,
		$"std/{module} did not emit CYLIB v1 IRBC");
	Assert(library.LoadPortableIr() is not null, $"std/{module} has no verified IRBC");
}

static void Assert(bool condition, string message) {
	if (!condition) throw new InvalidOperationException(message);
}

static void TryDeleteGitFixture(string path) {
	if (!Directory.Exists(path)) return;
	for (var attempt = 0; attempt < 3; attempt++) {
		try {
			foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
				File.SetAttributes(file, FileAttributes.Normal);
			Directory.Delete(path, recursive: true);
			return;
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
			if (attempt == 2)
				Console.Error.WriteLine($"WARN Git fixture cleanup (test assertions unaffected): {ex.Message}");
			else
				System.Threading.Thread.Sleep(100);
		}
	}
}
