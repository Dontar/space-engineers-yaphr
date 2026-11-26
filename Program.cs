using Sandbox.ModAPI.Ingame;
using SpaceEngineers.Game.ModAPI.Ingame;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using VRage.Game.ModAPI.Ingame;
using VRage.Game.ModAPI.Ingame.Utilities;
using VRageMath;

namespace IngameScript
{
    partial class Program : MyGridProgram
    {
        #region mdk preserve
        // Configuration options
        const string screenTag = "{Yaphr}"; // Tag name for the screen. Can be put either in the Name or in CustomData of blocks.
        const string craneGroup = "{Yaphr} Crane"; // Group name to be used for block comprising the crane to be put in.
        const string alignPID = "8/0/10/0";

        /* Source Code: https://github.com/Dontar/space-engineers-yaphr
         * =======================================================================================================================
         */
        #endregion

        const string RotationIndicatorY = "Yaw";
        const string RotationIndicatorX = "Pitch";
        const string RollIndicator = "Roll";
        const string MoveIndicatorX = "Left/Right";
        const string MoveIndicatorY = "Up/Down";
        const string MoveIndicatorZ = "Forward/Backward";

        CraneControlMenuManager menuSystem;
        string Mode = "off";
        bool KeepAlign = false;
        string Profile = "default";
        ITask _LogoTask;
        ITask _ControlTask;
        ITask _ParkTask;
        ITask _WorkTask;
        ITask _InverseKinematicTask;
        MyIni Config = new MyIni();
        MyCommandLine Cmd = new MyCommandLine();

        public Program() {
            Runtime.UpdateFrequency = UpdateFrequency.Update10;
            Util.Init(this);
            InitConfig();
            menuSystem = new CraneControlMenuManager(this);
            Task.RunTask(Util.StatusMonitorTask(this));
            Task.RunTask(RenderMenuTask()).Every(1.7f);
            _InverseKinematicTask = Task.RunTask(InverseKinematicTask()).Pause();
            _ControlTask = Task.RunTask(ControlCraneTask()).Pause();
            _ParkTask = Task.RunTask(PositionCraneTask("Park")).Pause();
            _WorkTask = Task.RunTask(PositionCraneTask("Work")).Pause();
            _LogoTask = Task.RunTask(Util.DisplayLogo("Y.A.P.H.R", Me.GetSurface(0)));
        }

        public void Main(string argument, UpdateType updateSource) {
            if (!string.IsNullOrEmpty(argument))
                ExecuteCommands(argument);

            if (!updateSource.HasFlag(UpdateType.Update10))
                return;

            if (Controllers.Count() == 0) {
                Util.Echo("No controller found.");
                return;
            }

            Memo.Of("OnCustomDataChanged", Me.CustomData, InitConfig);

            _ControlTask.Pause(Mode != "control");
            _ParkTask.Pause(Mode != "park");
            _WorkTask.Pause(Mode != "work");
            _InverseKinematicTask.Pause(Mode != "inverse");

            Task.Tick(Runtime.TimeSinceLastRun);
        }

        void ExecuteCommands(string argument) {
            var cmd = Cmd;
            if (cmd.TryParse(argument)) {
                var command = cmd.Argument(0).ToLower();
                Stop();
                switch (command) {
                    case "toggle":
                        Mode = Mode != "control" ? "control" : "off";
                        LockAndPowerOff(false);
                        break;
                    case "inverse":
                        Mode = Mode != "inverse" ? "inverse" : "off";
                        LockAndPowerOff(false);
                        break;
                    case "align":
                        KeepAlign = !KeepAlign;
                        break;
                    case "set_park":
                    case "set_work":
                        var info = System.Globalization.CultureInfo.CurrentCulture.TextInfo;
                        SavePositions(info.ToTitleCase(command.Substring(4)));
                        break;
                    case "park":
                    case "work":
                        Mode = command;
                        LockAndPowerOff(false);
                        break;
                    case "add":
                        AddProfile(cmd.Argument(1));
                        break;
                    case "set":
                        Profile = cmd.Argument(1);
                        break;
                    default:
                        if (menuSystem.ExecuteMenuCommands(cmd)) {
                            foreach (var s in Screens) {
                                menuSystem.Render(s);
                            }
                        }
                        break;
                }
            }
        }

        List<IMyShipController> Controllers => Memo.Of("Controllers_RefreshOn", 100, () => Util.GetBlocks<IMyShipController>(b => b.CanControlShip));

        List<IMyTextSurface> Screens => Memo.Of("Screens_RefreshOn", 5, () => Util.GetScreens(screenTag));

        // One wrapper per physical grid of the crane group. Ini values are looked up by
        // CustomName, so two grids sharing a name get separate wrappers (per-grid KeepAlignedTo,
        // per-grid control in the IK chain) that share the same stored per-name values.
        PistonMotorWrapper[] Sections => Memo.Of("Sections_OnConfigOrProfileChanged", new object[] { Me.CustomData, Profile }, () => {
            var blocks = GetCraneBlocks().ToList();

            var opts = new List<MyIniKey>();
            Config.GetKeys(opts);
            var iniSections = new Dictionary<string, Dictionary<string, string>>();
            Dictionary<string, string> sectionIni;
            foreach (var k in opts) {
                var p = k.Section.Split('/');
                var profile = p.Length < 2 ? "default" : p[0];
                if (profile != Profile) continue;
                var name = p[p.Length - 1];
                if (!iniSections.TryGetValue(name, out sectionIni)) {
                    sectionIni = new Dictionary<string, string>();
                    iniSections.Add(name, sectionIni);
                }
                sectionIni[k.Name] = Config.Get(k).ToString();
            }

            return blocks.Select(b => {
                Dictionary<string, string> ini;
                if (!iniSections.TryGetValue(b.CustomName, out ini))
                    ini = DefaultBlockIni();
                return new PistonMotorWrapper(b, ini);
            }).ToArray();
        });

        IMyTerminalBlock BaseBlock => Memo.Of("BaseBlock", Me.CustomData, () => {
            var blocks = Util.GetGroup<IMyMechanicalConnectionBlock>(craneGroup);
            return blocks.FirstOrDefault(b => !blocks.Any(o => o.TopGrid == b.CubeGrid));
        });

        // All mechanical connection blocks of the crane group, deduplicated to one physical
        // grid (CubeGrid). This is the identity that sections are built from.
        static IEnumerable<IMyMechanicalConnectionBlock> GetCraneBlocks() {
            return Util.GetGroup<IMyMechanicalConnectionBlock>(craneGroup, b => !(b is IMyMotorSuspension))
                .GroupBy(b => b.CubeGrid)
                .Select(g => g.First());
        }

        // Default ini for a block that has no section yet (fresh crane / newly added joint).
        static Dictionary<string, string> DefaultBlockIni() {
            var tempIni = new Dictionary<string, string>();
            Array.ForEach(InputNames, iName => tempIni.Add(iName, "0"));
            tempIni.Add("Tuning", "0/15/0/2");
            return tempIni;
        }

        void InitConfig() {
            if (string.IsNullOrEmpty(Me.CustomData) || !Config.TryParse(Me.CustomData)) {
                foreach (var b in GetCraneBlocks()) {
                    new PistonMotorWrapper(b, DefaultBlockIni()).UpdateIni(Profile, Config);
                }
                Me.CustomData = Config.ToString();
            }
        }

        bool OrientationAlign(PistonMotorWrapper descriptor) {
            if (KeepAlign && descriptor.KeepAlignedTo != "None") {
                var dirVector = BaseBlock.WorldMatrix.GetDirectionVector((Base6Directions.Direction)Enum.Parse(typeof(Base6Directions.Direction), descriptor.KeepAlignedTo));
                descriptor.SetPosition(dirVector, alignPID);
                return true;
            }
            return false;
        }

        IEnumerable ControlCraneTask() {
            while (true) {
                var controller = Controllers.FirstOrDefault(c => c.IsUnderControl);
                foreach (var descriptor in Sections) {
                    if (!OrientationAlign(descriptor)) {
                        var direction = ReadControllerValue(controller, descriptor.OP);
                        descriptor.Control(direction);
                    }
                }
                yield return null;
            }
        }

        IEnumerable PositionCraneTask(string position) {
            while (true) {
                if (Sections.Select(d => d.SetPosition(position)).ToArray().All(d => d)) {
                    Mode = position == "Park" ? "off" : "control";
                    Stop();
                    LockAndPowerOff(Mode == "off");
                }
                yield return null;
            }
        }

        void SavePositions(string optName) {
            var ini = Config;
            foreach (var info in Sections) {
                if (info.Blocks.Length == 0)
                    continue;
                ini.Set($"{Profile}/{info.Section}", optName, $"15/{info.PIDTune[1]}/{info.PIDTune[2]}/{info.PIDTune[3]}/{info.Position}");
            }
            Me.CustomData = ini.ToString();
        }

        IEnumerable RenderMenuTask() {
            var pbScreen = Me.GetSurface(0);
            while (true) {
                var pauseLogo = false;
                foreach (var s in Screens) {
                    if (s == pbScreen)
                        pauseLogo = true;
                    menuSystem.Render(s);
                }
                _LogoTask.Pause(pauseLogo);
                yield return null;
            }
        }

        float ReadControllerValue(IMyShipController controller, string name) {
            if (controller == null)
                return 0;
            switch (name) {
                case MoveIndicatorX:
                    return controller.MoveIndicator.X;
                case MoveIndicatorY:
                    return controller.MoveIndicator.Y;
                case MoveIndicatorZ:
                    return controller.MoveIndicator.Z;
                case RollIndicator:
                    return controller.RollIndicator;
                case RotationIndicatorY:
                    return controller.RotationIndicator.Y;
                case RotationIndicatorX:
                    return controller.RotationIndicator.X;
                default:
                    return 0;
            }
        }

        void AddProfile(string v) {
            var opts = new List<MyIniKey>();
            Config.GetKeys(opts);

            var p = opts.Select(k => {
                var t = k.Section.Split('/');
                var profile = t.Length < 2 ? "default" : t.First();
                var section = t.Last();
                return new {
                    k.Name,
                    Section = section,
                    Profile = profile,
                    Value = Config.Get(k).ToString()
                };
            });

            if (p.Any(k => k.Profile == v))
                return;

            foreach (var i in p.Where(k => k.Profile == "default")) {
                Config.Set($"{v}/{i.Section}", i.Name, i.Value);
                Me.CustomData = Config.ToString();
            }
        }

        void Stop() {
            foreach (var s in Sections) {
                s.Reset();
                s.SetSpeed(0);
            }
        }

        void LockAndPowerOff(bool locked) {
            foreach (var s in Sections) {
                s.Reset();
                s.SetEnabledAndLock(locked);
            }
        }
    }
}
