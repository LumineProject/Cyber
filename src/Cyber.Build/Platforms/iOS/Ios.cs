using System.Security;
using System.Text;
using System.Xml.Linq;

namespace Cyber.Build;

internal static class Ios {
	public static void Build(MobileSettings settings, Options options) {
		if (!OperatingSystem.IsMacOS() && !options.Plan)
			throw new BuildError("Apple SDK/Xcode is required. Build iOS on a Mac or macOS CI runner.");
		var simulator = options.Target == "ios-simulator-arm64";
		var sdk = simulator ? "iphonesimulator" : "iphoneos";
		var triple = $"arm64-apple-ios{settings.IosMinimum}" + (simulator ? "-simulator" : "");
		var build = Path.Combine(settings.OutputDirectory, options.Target);
		if (options.Plan) {
			Exec.PrintPlan("iOS " + (simulator ? "Simulator" : "device"), settings, triple,
				simulator ? ".app" : ".xcarchive / signed IPA with --export-options");
			return;
		}
		if (options.ExportOptions is not null && (simulator || !File.Exists(options.ExportOptions)))
			throw new BuildError("--export-options requires a valid plist and an iOS device build.");
		var clang = Exec.Capture("xcrun", ["--sdk", sdk, "--find", "clang"], settings.ProjectDirectory);
		var cpp = Exec.Capture("xcrun", ["--sdk", sdk, "--find", "clang++"], settings.ProjectDirectory);
		var archiver = Exec.Capture("xcrun", ["--sdk", sdk, "--find", "ar"], settings.ProjectDirectory);
		var sysroot = Exec.Capture("xcrun", ["--sdk", sdk, "--show-sdk-path"], settings.ProjectDirectory);
		var libraryDir = Path.Combine(build, "native");
		var library = Path.Combine(libraryDir, "lib" + settings.Name + ".a");
		Directory.CreateDirectory(libraryDir);
		Exec.CompileCyber(settings, options, triple, clang, cpp, archiver, sysroot, library,
			Path.Combine(build, "obj"));

		var xcode = Path.Combine(build, "xcode");
		Directory.CreateDirectory(xcode);
		File.Copy(library, Path.Combine(xcode, "libGame.a"), true);
		File.Copy(Path.Combine(libraryDir, settings.Name + ".h"), Path.Combine(xcode, settings.Name + ".h"), true);
		File.Copy(Path.Combine(libraryDir, settings.Name + ".hpp"), Path.Combine(xcode, settings.Name + ".hpp"), true);
		File.Copy(Exec.Support(Path.Combine("ios", "main.mm")), Path.Combine(xcode, "main.mm"), true);
		var targetAssets = Path.Combine(xcode, "Assets");
		if (Directory.Exists(targetAssets)) Directory.Delete(targetAssets, recursive: true);
		if (settings.Assets is not null) Exec.CopyTree(settings.Assets, targetAssets);
		GeneratePlist(settings, xcode);
		GenerateXcodeProject(settings, xcode);

		var xcodeproj = Path.Combine(xcode, "Game.xcodeproj");
		var derived = Path.Combine(build, "DerivedData");
		var args = new List<string> {
			"-project", xcodeproj, "-scheme", "Game", "-configuration", options.Release ? "Release" : "Debug",
			"-sdk", sdk, "-destination", simulator ? "generic/platform=iOS Simulator" : "generic/platform=iOS",
			"-derivedDataPath", derived,
		};
		args.Add("ARCHS=arm64");
		if (settings.Team is null)
			args.Add("CODE_SIGNING_ALLOWED=NO");
		else
			args.Add("DEVELOPMENT_TEAM=" + settings.Team);
		if (simulator) {
			args.Add("build");
			Exec.Run("xcodebuild", args, xcode, stage: "Building iOS Simulator app");
			var product = Path.Combine(derived, "Build", "Products",
				options.Release ? "Release-iphonesimulator" : "Debug-iphonesimulator", "Game.app");
			if (!Directory.Exists(product)) throw new BuildError("Expected iOS simulator .app was not produced: " + product);
			Console.WriteLine("Simulator app: " + product);
		} else {
			var archive = Path.Combine(build, "Game.xcarchive");
			args.AddRange(["-archivePath", archive, "archive"]);
			Exec.Run("xcodebuild", args, xcode, stage: "Archiving iOS app");
			Console.WriteLine("iOS archive: " + archive);
			if (options.ExportOptions is not null) {
				var exportDir = Path.Combine(build, "export");
				Exec.Run("xcodebuild", ["-exportArchive", "-archivePath", archive, "-exportPath", exportDir,
					"-exportOptionsPlist", Path.GetFullPath(options.ExportOptions)], xcode,
					stage: "Exporting signed iOS IPA");
				Console.WriteLine("Signed iOS export: " + exportDir);
			} else Console.WriteLine("Unsigned/development archive: signed IPA export requires --export-options and valid Xcode signing certificates/profiles.");
		}
	}

	private static void GeneratePlist(MobileSettings settings, string xcode) {
		// Info.plist format remains a standard XML property list. Values are XML-escaped.
		static string Escape(string s) => SecurityElement.Escape(s) ?? "";
        File.WriteAllText(Path.Combine(xcode, "Info.plist"), $$"""
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0"><dict>
              <key>CFBundleDevelopmentRegion</key><string>en</string>
              <key>CFBundleExecutable</key><string>$(EXECUTABLE_NAME)</string>
              <key>CFBundleIdentifier</key><string>$(PRODUCT_BUNDLE_IDENTIFIER)</string>
              <key>CFBundleInfoDictionaryVersion</key><string>6.0</string>
              <key>CFBundleName</key><string>{{Escape(settings.DisplayName)}}</string>
              <key>CFBundleDisplayName</key><string>{{Escape(settings.DisplayName)}}</string>
              <key>CFBundlePackageType</key><string>APPL</string>
              <key>CFBundleShortVersionString</key><string>{{Escape(settings.VersionName)}}</string>
              <key>CFBundleVersion</key><string>{{settings.VersionCode}}</string>
              <key>LSRequiresIPhoneOS</key><true/>
              <key>UILaunchStoryboardName</key><string>LaunchScreen</string>
              <key>UIRequiredDeviceCapabilities</key><array><string>arm64</string></array>
              <key>UISupportedInterfaceOrientations</key><array><string>UIInterfaceOrientationLandscapeLeft</string><string>UIInterfaceOrientationLandscapeRight</string></array>
              <key>UIApplicationSupportsIndirectInputEvents</key><true/>
            </dict></plist>
            """);
		File.Copy(Exec.Support(Path.Combine("ios", "LaunchScreen.storyboard")), Path.Combine(xcode,
			"LaunchScreen.storyboard"), true);
	}

	private static void GenerateXcodeProject(MobileSettings settings, string root) {
		var project = Path.Combine(root, "Game.xcodeproj");
		Directory.CreateDirectory(project);
		// Xcode OpenStep syntax: identifiers are generated constants; user-controlled strings
		// are escaped and injected only as quoted build setting values.
		static string Escape(string input) => "\"" + input.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n",
			" ") + "\"";
		var team = settings.Team is null ? "CODE_SIGNING_ALLOWED = NO;" :
			"DEVELOPMENT_TEAM = " + Escape(settings.Team) + "; CODE_SIGN_STYLE = Automatic;";
		var assetsBuild = settings.Assets is null ? "" : "AAA000000000000000000005 /* Assets in Resources */,";
		var assetsFile = settings.Assets is null ? "" :
			"AAA000000000000000000005 /* Assets in Resources */ = {isa = PBXBuildFile; fileRef = BBB000000000000000000005 /* Assets */; };";
		var assetsRef = settings.Assets is null ? "" :
			"BBB000000000000000000005 /* Assets */ = {isa = PBXFileReference; lastKnownFileType = folder; path = Assets; sourceTree = \"<group>\"; };";
		var assetsGroup = settings.Assets is null ? "" : "BBB000000000000000000005 /* Assets */,";
        var text = $$"""
            // !$*UTF8*$!
            {
              archiveVersion = 1;
              classes = {};
              objectVersion = 56;
              objects = {
                AAA000000000000000000001 /* main in Sources */ = {isa = PBXBuildFile; fileRef = BBB000000000000000000001 /* main.mm */; };
                AAA000000000000000000002 /* libGame in Frameworks */ = {isa = PBXBuildFile; fileRef = BBB000000000000000000002 /* libGame.a */; };
                AAA000000000000000000003 /* LaunchScreen in Resources */ = {isa = PBXBuildFile; fileRef = BBB000000000000000000003 /* LaunchScreen.storyboard */; };
                {{assetsFile}}
                BBB000000000000000000001 /* main.mm */ = {isa = PBXFileReference; lastKnownFileType = sourcecode.cpp.objcpp; path = main.mm; sourceTree = "<group>"; };
                BBB000000000000000000002 /* libGame.a */ = {isa = PBXFileReference; lastKnownFileType = archive.ar; path = libGame.a; sourceTree = "<group>"; };
                BBB000000000000000000003 /* LaunchScreen.storyboard */ = {isa = PBXFileReference; lastKnownFileType = file.storyboard; path = LaunchScreen.storyboard; sourceTree = "<group>"; };
                BBB000000000000000000004 /* Info.plist */ = {isa = PBXFileReference; lastKnownFileType = text.plist.xml; path = Info.plist; sourceTree = "<group>"; };
                {{assetsRef}}
                CCC000000000000000000001 /* PBXFrameworksBuildPhase */ = {isa = PBXFrameworksBuildPhase; buildActionMask = 2147483647; files = (AAA000000000000000000002,); runOnlyForDeploymentPostprocessing = 0; };
                CCC000000000000000000002 /* PBXSourcesBuildPhase */ = {isa = PBXSourcesBuildPhase; buildActionMask = 2147483647; files = (AAA000000000000000000001,); runOnlyForDeploymentPostprocessing = 0; };
                CCC000000000000000000003 /* PBXResourcesBuildPhase */ = {isa = PBXResourcesBuildPhase; buildActionMask = 2147483647; files = (AAA000000000000000000003, {{assetsBuild}}); runOnlyForDeploymentPostprocessing = 0; };
                DDD000000000000000000001 /* PBXGroup */ = {isa = PBXGroup; children = (BBB000000000000000000001, BBB000000000000000000002, BBB000000000000000000003, BBB000000000000000000004, {{assetsGroup}}); sourceTree = "<group>"; };
                EEE000000000000000000001 /* PBXNativeTarget */ = {
                  isa = PBXNativeTarget; buildConfigurationList = FFF000000000000000000002;
                  buildPhases = (CCC000000000000000000002, CCC000000000000000000001, CCC000000000000000000003);
                  buildRules = (); dependencies = (); name = Game; productName = Game;
                  productReference = BBB000000000000000000006; productType = "com.apple.product-type.application";
                };
                BBB000000000000000000006 /* Game.app */ = {isa = PBXFileReference; explicitFileType = wrapper.application; includeInIndex = 0; path = Game.app; sourceTree = BUILT_PRODUCTS_DIR; };
                EEE000000000000000000002 /* PBXProject */ = {
                  isa = PBXProject; attributes = { BuildIndependentTargetsInParallel = YES; LastUpgradeCheck = 1600;
                    TargetAttributes = { EEE000000000000000000001 = { CreatedOnToolsVersion = 16.0; }; }; };
                  buildConfigurationList = FFF000000000000000000001;
                  compatibilityVersion = "Xcode 14.0"; developmentRegion = en;
                  hasScannedForEncodings = 0; knownRegions = (en, Base);
                  mainGroup = DDD000000000000000000001; productRefGroup = DDD000000000000000000002;
                  projectDirPath = ""; projectRoot = ""; targets = (EEE000000000000000000001,);
                };
                DDD000000000000000000002 /* Products */ = {isa = PBXGroup; children = (BBB000000000000000000006,); name = Products; sourceTree = "<group>"; };
                FFF000000000000000000001 /* Project configurations */ = {isa = XCConfigurationList; buildConfigurations = (111000000000000000000001, 111000000000000000000002); defaultConfigurationIsVisible = 0; defaultConfigurationName = Release; };
                FFF000000000000000000002 /* Target configurations */ = {isa = XCConfigurationList; buildConfigurations = (111000000000000000000003, 111000000000000000000004); defaultConfigurationIsVisible = 0; defaultConfigurationName = Release; };
                111000000000000000000001 = {isa = XCBuildConfiguration; buildSettings = { SDKROOT = iphoneos; }; name = Debug; };
                111000000000000000000002 = {isa = XCBuildConfiguration; buildSettings = { SDKROOT = iphoneos; }; name = Release; };
                111000000000000000000003 = {isa = XCBuildConfiguration; buildSettings = {
                  CLANG_ENABLE_MODULES = YES;
                  CODE_SIGN_STYLE = Automatic;
                  {{team}}
                  GENERATE_INFOPLIST_FILE = NO;
                  INFOPLIST_FILE = Info.plist;
                  IPHONEOS_DEPLOYMENT_TARGET = {{Escape(settings.IosMinimum)}};
                  PRODUCT_BUNDLE_IDENTIFIER = {{Escape(settings.AppId)}};
                  PRODUCT_NAME = Game;
                  TARGETED_DEVICE_FAMILY = "1,2";
                  HEADER_SEARCH_PATHS = "$(PROJECT_DIR)";
                }; name = Debug; };
                111000000000000000000004 = {isa = XCBuildConfiguration; buildSettings = {
                  CLANG_ENABLE_MODULES = YES;
                  CODE_SIGN_STYLE = Automatic;
                  {{team}}
                  GENERATE_INFOPLIST_FILE = NO;
                  INFOPLIST_FILE = Info.plist;
                  IPHONEOS_DEPLOYMENT_TARGET = {{Escape(settings.IosMinimum)}};
                  PRODUCT_BUNDLE_IDENTIFIER = {{Escape(settings.AppId)}};
                  PRODUCT_NAME = Game;
                  TARGETED_DEVICE_FAMILY = "1,2";
                  HEADER_SEARCH_PATHS = "$(PROJECT_DIR)";
                }; name = Release; };
              };
              rootObject = EEE000000000000000000002;
            }
            """;
		// The compiler-generated facade is named <Project>.hpp, and main.mm is compiled with
		// -include through OTHER_CPLUSPLUSFLAGS so the glue stays identical for any project name.
		text = text.Replace("HEADER_SEARCH_PATHS = \"$(PROJECT_DIR)\";",
			"HEADER_SEARCH_PATHS = \"$(PROJECT_DIR)\"; OTHER_CPLUSPLUSFLAGS = (\"-include\", " + Escape(settings.Name + ".hpp") + "); OTHER_LDFLAGS = (\"-framework\", \"QuartzCore\");");
		File.WriteAllText(Path.Combine(project, "project.pbxproj"), text);
		Directory.CreateDirectory(Path.Combine(project, "xcshareddata", "xcschemes"));
        File.WriteAllText(Path.Combine(project, "xcshareddata", "xcschemes", "Game.xcscheme"), """
            <?xml version="1.0" encoding="UTF-8"?>
            <Scheme LastUpgradeVersion="1600" version="1.3">
              <BuildAction parallelizeBuildables="YES" buildImplicitDependencies="YES">
                <BuildActionEntries><BuildActionEntry buildForTesting="YES" buildForRunning="YES" buildForProfiling="YES" buildForArchiving="YES" buildForAnalyzing="YES">
                  <BuildableReference BuildableIdentifier="primary" BlueprintIdentifier="EEE000000000000000000001" BuildableName="Game.app" BlueprintName="Game" ReferencedContainer="container:Game.xcodeproj"/>
                </BuildActionEntry></BuildActionEntries>
              </BuildAction>
              <LaunchAction buildConfiguration="Debug" selectedDebuggerIdentifier="Xcode.DebuggerFoundation.Debugger.LLDB" selectedLauncherIdentifier="Xcode.DebuggerFoundation.Launcher.LLDB" launchStyle="0" useCustomWorkingDirectory="NO" ignoresPersistentStateOnLaunch="NO" debugDocumentVersioning="YES" debugServiceExtension="internal" allowLocationSimulation="YES">
                <BuildableProductRunnable runnableDebuggingMode="0"><BuildableReference BuildableIdentifier="primary" BlueprintIdentifier="EEE000000000000000000001" BuildableName="Game.app" BlueprintName="Game" ReferencedContainer="container:Game.xcodeproj"/></BuildableProductRunnable>
              </LaunchAction>
            </Scheme>
            """);
	}
}
