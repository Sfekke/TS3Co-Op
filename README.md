# \# TS3Co-Op

# 

# A co-op mod for \*\*The Sims 3\*\*.

# 

# Very Early development. Right now the dev repo contains a "hello world" package and the build tooling.

# 

# Free and open source under \*\*GPLv3\*\*. This mod will never be paywalled.

# 

# \---

# 

# \## General idea :

# 

# \- \*\*Server:\*\* syncs the world, time, townies, non-player households and world events (bills, paper delivery, time, mood syncing, townies).

# \- \*\*Clients:\*\* each player's game runs their own household and interactions, and gets events from the server.

# \- \*\*Bridge:\*\* Through a small script the bridge link client/server together. Hopefully running on Windows and on Linux (Through Wine/Proton).

# 

# \## Repo layout

# 

# | Path | What it is |

# |---|---|

# | `src/TS3CoOp.Mod/` | The script mod itself (.NET 2.0 class library, loaded by the game) |

# | `src/TS3CoOp.Mod/Tuning/` | Tuning XML |

# | `tools/TS3CoOp.Packer/` | Turns the built DLL into `TS3CoOp.package` (easy troubleshooting, no need for S3PE once setup) |

# | `ref/` | The game's own DLLs to compile against. \*\*Not committed\*\*, you extract them yourself (see below) |

# | `Directory.Build.props` | Shared build settings for every project, loads `Local.props` |

# | `Local.props.example` | Template for your machine-specific paths |

# | `docs/` | Design notes |

# 

# \---

# 

# \## Getting started

# 

# \### 1. What you need

# 

# \- \*\*The Sims 3\*\* (any edition; Steam, EA App, discs all work)

# \- \*\*Visual Studio 2022 Community\*\* (17.13 or newer, for `.slnx` support) with the \*\*.NET desktop development\*\* workload. This includes the .NET 8 SDK the packer uses.

# \- \*\*.NET Framework 3.5\*\* It provides the reference assemblies for targeting .NET v2.0.

# \- \*\*S3PE\*\* For extracting the game's DLLs once and setting up the IDE.

# \- Recommended: \*\*NRaas ErrorTrap\*\*, which shows script errors in game instead of failing silently.

# 

# \### 2. Extract the game's DLLs into `ref/`

# 

# The mod compiles against the game's own script assemblies.

# 

# They're EA's files, so they're \*\*not in this repo\*\*; you take them from your own install that you legally obtained.

# 

# Neither I or anyone else working on this project claims to be associated with EA/Maxis in any way, shape or form.

# 

# 1\. Go to your game's `Game\\Bin` folder (Steam: `C:\\Program Files (x86)\\Steam\\steamapps\\common\\The Sims 3\\Game\\Bin`, EA: `C:\\Program Files\\EA Games\\The Sims 3\\Game\\Bin`).

# 2\. Copy each package below to separate folder. 

# 3\. Open them in S3PE. For each `S3SA` entry, select it and use \*\*Grid -> Assembly -> Export\*\*, then save it under the assembly's name.

# 4\. Put all 10 DLLs directly in `ref/`.

# 

# | Package | DLLs to export |

# |---|---|

# | `simcore.package` | `mscorlib.dll`, `System.dll`, `System.Xml.dll` |

# | `scripts.package` | `ScriptCore.dll`, `SimIFace.dll`, `Sims3Metadata.dll` |

# | `gameplay.package` | `Sims3GameplaySystems.dll`, `Sims3GameplayObjects.dll`, `Sims3StoreObjects.dll`, `UI.dll` |

# 

# > Tip: in S3PE's export dialog the file filter is set to `Exported files (S3\_\*.\*)`. Switch it to \*All files\* if you can't see your DLL.

# 

# \### 3. Set up `Local.props`

# 

# `Local.props` holds paths that are different on every PC. It's in `.gitignore`, so it never gets committed.

# 

# 1\. Copy `Local.props.example` to `Local.props` in the repo root.

# 2\. Fill in your paths:

# 

# ```xml

# <Project>

# &#x20; <PropertyGroup>

# &#x20;   <!-- Your game's Bin folder -->

# &#x20;   <TS3GameBin>D:\\Steam\\steamapps\\common\\The Sims 3\\Game\\Bin</TS3GameBin>

# &#x20;   <!-- Where the built package gets copied. Leave empty to skip copying. -->

# &#x20;   <TS3ModsPackages>C:\\Users\\You\\Documents\\Electronic Arts\\The Sims 3\\Mods\\Packages</TS3ModsPackages>

# &#x20; </PropertyGroup>

# </Project>

# ```

# 

# If you've never used mods: create `Documents\\Electronic Arts\\The Sims 3\\Mods\\Packages` and put a `Resource.cfg` in the `Mods` folder (the standard one from Mod The Sims).

# 

# \### 4. Build and test

# 

# 1\. Open `TS3CoOp.slnx` in Visual Studio.

# 2\. \*\*Close the game\*\* (it locks the package, so the copy would fail).

# 3\. \*\*Build -> Build Solution\*\* (Ctrl+Shift+B).

# 4\. Start the game and load a save. After about a minute in-game you should see \*\*"TS3Co-Op loaded!"\*\*.

# 

# That's the whole development loop: \*\*edit, build, start the game.\*\*

# 

# \---

# 

# \## How the build works

# 

# When `TS3CoOp.Mod` finishes building, `tools/TS3CoOp.Packer/TS3CoOp.Packer.targets` (imported at the bottom of `TS3CoOp.Mod.csproj`) takes over:

# 

# 1\. It builds the packer (in Release, so it doesn't clash with VS building the Debug copy).

# 2\. It runs the packer with the freshly built `TS3CoOp.dll` and `Tuning/TS3CoOp.Instantiator.xml`. The result is `src/TS3CoOp.Mod/bin/<Config>/TS3CoOp.package`.

# 3\. If `TS3ModsPackages` is set and the folder exists, it copies the package there. Otherwise you get a warning and the package stays in `bin`.

# 

# The build output ends with:

# 

# ```

# TS3CoOp.Packer: wrote ...\\src\\TS3CoOp.Mod\\bin\\Debug\\TS3CoOp.package

# TS3CoOp.Packer: copied to ...\\Mods\\Packages\\TS3CoOp.package

# ```

# 

# To build without packing: `msbuild /p:TS3SkipPack=true`.

# 

# \### What the packer puts in the package

# 

# | Resource | Type | Instance | Contents |

# |---|---|---|---|

# | S3SA (script assembly) | `0x073FAA07` | `0x3249DBB7A4DA382A` = FNV64("TS3CoOp") | `TS3CoOp.dll` |

# | \_XML (tuning) | `0x0333406C` | `0x865954CE77F9B24C` = FNV64("TS3CoOp.Instantiator") | the tuning XML |

# 

# The game finds resources by the FNV-1 64-bit hash of their lowercased name. So if you ever rename the assembly or the `Instantiator` class, the names in `Program.cs` have to change too.

# 

# You can also run the packer by hand:

# 

# ```

# dotnet run --project tools\\TS3CoOp.Packer -- --dll <TS3CoOp.dll> --tuning <xml> --out <TS3CoOp.package> \[--copy-to <Mods\\Packages>]

# ```

# 

# \### About the mod project

# 

# `TS3CoOp.Mod.csproj` is unusual on purpose. The game runs its own old Mono/.NET 2.0 runtime, so:

# 

# \- It targets \*\*.NET Framework v2.0\*\*, \*\*x86\*\*.

# \- `NoStdLib` and `DisableImplicitFrameworkReferences` are on, so it compiles against the game's `mscorlib` from `ref/` instead of Windows'.

# \- Every reference has a `HintPath` into `ref/` (via `$(TS3RefDir)`) and \*\*Copy Local = False\*\*. The game already has these DLLs, so only `TS3CoOp.dll` ends up in `bin`.

# \- \*\*No LINQ, no async, no `System.Core`\*\*. The game doesn't have them.

# 

# \---

# 

# \## Troubleshooting

# 

# | Problem | Fix |

# |---|---|

# | `could not copy to ... (is the game running?)` | Close the game and build again. |

# | Warning `TS3ModsPackages not set or folder missing` | Check the path in `Local.props`. |

# | Reference errors / yellow warning icons on references | A DLL is missing from `ref/`. All ten need to be there. |

# | No "loaded" message in game | Make sure there's only one `TS3CoOp.package` in `Mods\\Packages`, and that `Resource.cfg` is present. Install NRaas ErrorTrap to see script errors. |

# | Nothing rebuilt after a change | VS skips unchanged projects. Use \*\*Build > Rebuild Solution\*\*. |

# 

# \## Credits

# 

# \- The S3SA writer in `tools/TS3CoOp.Packer/ScriptResource.cs` is ported from s3pi by Peter L Jones (GPLv3).

# \- Some ideas come from Sims3Online (MIT). Code borrowed from it keeps its MIT notice.

# 

