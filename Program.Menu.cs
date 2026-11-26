using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Sandbox.ModAPI.Ingame;
using VRageMath;

namespace IngameScript
{
    partial class Program
    {
        class CraneControlMenuManager : MenuManager
        {
            public CraneControlMenuManager(Program program) : base(program) {
                var p = program;
                var mainMenu = CreateMenu("Crane control");
                mainMenu.AddArray(new OptionItem[] {
                    new OptionItem { Label = "Configuration >", Action = (menu, index) => BuildPidControlsMenu() },
                    new OptionItem { Label = "Profile", Value = (_,__) => p.Profile, IncDec = (_, __, d) => {
                        var sections = new List<string>();
                        p.Config.GetSections(sections);
                        var allProfiles = sections.Select(s => s.Split('/')[0]).Distinct().ToArray();
                        p.Profile = allProfiles[(Array.IndexOf(allProfiles, p.Profile) + d + (d < 0 ? allProfiles.Length : 0)) % allProfiles.Length];
                    }},
                    new OptionItem { Label = "Mode", Value = (_, __) => p.Mode, Action = (_, __) => p.ExecuteCommands("toggle_mode") },
                    new OptionItem { Label = "KeepAlign", Value = (_, __) => p.KeepAlign.ToString()},
                    new OptionItem { Label = "Park", Action = (menu, index) => p.ExecuteCommands("park") },
                    new OptionItem { Label = "Work", Action = (menu, index) => p.ExecuteCommands("work") },
                    new OptionItem { Label = "Set Park position", Action = (menu, index) => p.ExecuteCommands("set_park") },
                    new OptionItem { Label = "Set Work position", Action = (menu, index) => p.ExecuteCommands("set_work") },
                });
            }

            void BuildPidControlsMenu() {
                var blocksMenu = CreateMenu("Configuration");

                var blocks = GetCraneBlocks().ToList();

                if (blocks.Count() == 0) {
                    blocksMenu.Add(new OptionItem { Label = "-- No blocks found!!! --" });
                    return;
                }

                // One menu entry per physical grid; grids sharing a CustomName get a
                // (2), (3), ... suffix so they are distinguishable.
                var sectionsByGrid = program.Sections.ToDictionary(s => s.CubeGrid);
                var seen = new Dictionary<string, int>();
                var result = blocks.Select(b => {
                    int n = 0;
                    if (seen.TryGetValue(b.CustomName, out n))
                        n = n + 1;
                    else
                        n = 1;
                    seen[b.CustomName] = n;

                    PistonMotorWrapper wrapper;
                    if (!sectionsByGrid.TryGetValue(b.CubeGrid, out wrapper))
                        wrapper = new PistonMotorWrapper(b, DefaultBlockIni());

                    var label = n > 1 ? $"{b.CustomName} ({n})" : b.CustomName;
                    return new { Label = label, Wrapper = wrapper };
                });

                blocksMenu.AddArray(result.Select(info => new OptionItem { Label = info.Label + " >", Action = (_, i) => BuildPidControlsSubMenu(info.Wrapper) }).ToArray());
            }

            void BuildPidControlsSubMenu(PistonMotorWrapper info) {
                var p = program;
                var step = 1f;
                var pidMenu = CreateMenu(info.Section);
                pidMenu.AddArray(new OptionItem[] {
                    new OptionItem { Label = "Save", Action = (m, j) => {
                        var myIni = p.Config;
                        info.UpdateIni(p.Profile, myIni);
                        p.Me.CustomData = myIni.ToString();
                        m[1].Label = "Save";
                    }},

                    new OptionItem { Label = "Align To", Value = (m, j) => info.KeepAlignedTo.ToString(), IncDec = (m, j, d) => {
                        info.KeepAlignedTo = Directions[(Array.IndexOf(Directions, info.KeepAlignedTo) + d + (d < 0 ? Directions.Length : 0)) % Directions.Length];
                        m[1].Label = ".Save";
                    }},

                    new OptionItem { Label = "Control input", Value = (m, j) => info.OP, IncDec = (m, j, d) => {
                        info.OP = InputNames[(Array.IndexOf(InputNames, info.OP) + d + (d < 0 ? InputNames.Length : 0)) % InputNames.Length];
                        m[1].Label = ".Save";
                    }},

                    new OptionItem { Label = "Control gain",  Value = (m, j) => info.DesiredVelocity.ToString(), IncDec = (m, j, d) => {
                        info.DesiredVelocity += -d / step;
                        m[1].Label = ".Save";
                    }},

                    new OptionItem { Label = "Step",          Value = (m, j) => $"1 / {step}", IncDec = (m, j, d) => {
                        step = Math.Max(1, step + -d);
                        m[1].Label = ".Save";
                    }},

                    new OptionItem { Label = "Kp",            Value = (m, j) => info.PIDTune[0].ToString(), IncDec = (m, j, d) => {
                        info.PIDTune[0] += -d / step;
                        m[1].Label = ".Save";
                    }},

                    new OptionItem { Label = "Ki",            Value = (m, j) => info.PIDTune[1].ToString(), IncDec = (m, j, d) => {
                        info.PIDTune[1] += -d / step;
                        m[1].Label = ".Save";
                    }},

                    new OptionItem { Label = "Kd",            Value = (m, j) => info.PIDTune[2].ToString(), IncDec = (m, j, d) => {
                        info.PIDTune[2] += -d / step;
                        m[1].Label = ".Save";
                    }},

                    new OptionItem { Label = "Decay",         Value = (m, j) => info.PIDTune[3].ToString(), IncDec = (m, j, d) => {
                        info.PIDTune[3] += -d / step;
                        m[1].Label = ".Save";
                    }},
                });
            }
        }
    }
}
