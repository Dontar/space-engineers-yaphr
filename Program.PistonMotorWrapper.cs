using Sandbox.ModAPI.Ingame;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using VRage.Game;
using VRage.Game.ModAPI.Ingame;
using VRage.Game.ModAPI.Ingame.Utilities;
using VRageMath;

namespace IngameScript
{
    partial class Program
    {
        static readonly string[] InputNames = new string[] { RotationIndicatorX, RotationIndicatorY, RollIndicator, MoveIndicatorX, MoveIndicatorY, MoveIndicatorZ };
        static string[] Directions = Array.ConvertAll(Base6Directions.EnumDirections, i => i.ToString()).Prepend("None").ToArray();
        class PistonMotorWrapper : PID
        {
            public IMyMechanicalConnectionBlock[] Blocks;
            public Dictionary<string, string> INI;
            public string OP;
            public double DesiredVelocity = 0;
            public double[] PIDTune;
            public string Section;
            public string KeepAlignedTo;

            public IMyMechanicalConnectionBlock Block => Blocks[0];
            public IMyCubeGrid TopGrid => Block.TopGrid;
            public IMyCubeGrid CubeGrid => Block.CubeGrid;
            public Vector3D GetPosition() => Block.GetPosition();

            // Built from a specific physical grid. Section (the ini section name) is the block's
            // CustomName, but the wrapper is bound to this single grid — two grids sharing a name
            // get two wrappers that share the same per-name ini values.
            public PistonMotorWrapper(IMyMechanicalConnectionBlock block, Dictionary<string, string> ini) : base(0, 0, 0, 1d / 6d, 0) {
                var op = ini.FirstOrDefault(o => InputNames.Contains(o.Key) && o.Value != "0");

                Blocks = new[] { block };
                INI = ini;
                Section = block.CustomName;
                OP = op.Key ?? "None";
                double.TryParse(op.Value, out DesiredVelocity);

                PIDTune = ini.GetValueOrDefault("Tuning", "0/15/0/2").Split('/').Select(double.Parse).ToArray();
                KeepAlignedTo = ini.GetValueOrDefault("KeepAlignedTo", "None");
                Tune(PIDTune);
            }

            public PistonMotorWrapper(IMyMechanicalConnectionBlock[] blocks) : base(0, 0, 0, 1d / 60d, 0) {
                Blocks = blocks;
                Tune(new[] { 0d, 15d, 0d, 2d });
            }

            public void UpdateIni(string Profile, MyIni ini) {
                INI.Remove(OP);
                INI.Add(OP, DesiredVelocity.ToString());
                INI.ToList().ForEach(k => {
                    ini.DeleteSection(Section);
                    ini.Set($"{Profile}/{Section}", k.Key, InputNames.Contains(k.Key) && k.Key != OP ? "0" : k.Value);
                });
                ini.Set($"{Profile}/{Section}", "Tuning", string.Join("/", PIDTune));
                ini.Set($"{Profile}/{Section}", "KeepAlignedTo", KeepAlignedTo);
            }

            public void Control(float direction) {
                if (Blocks.Length == 0)
                    return;
                var time = Task.CurrentTaskLastRun.TotalSeconds;
                var block = Blocks.First();
                var targetVelocity = MathHelper.Clamp(DesiredVelocity, -MaxVelocity, MaxVelocity);

                var error = targetVelocity * direction - Velocity;

                var output = (float)Math.Round(Signal(error, time, PIDTune), 3);
                SetSpeed(output);
            }

            public bool SetPosition(string position) {
                if (!INI.ContainsKey(position) || Blocks.Length == 0)
                    return true;
                var time = Task.CurrentTaskLastRun.TotalSeconds;
                var value = INI[position].Split('/');
                var desiredPos = value.Skip(4).Select(float.Parse).FirstOrDefault();
                var tune = value.Take(4).Select(double.Parse).ToArray();
                var block = Blocks.First();

                var error = !IsPiston(block) ? MathHelper.WrapAngle(desiredPos - Position) : desiredPos - Position;

                var output = (float)Math.Round(Signal(error, time, tune), 3);
                SetSpeed(output);
                return Math.Abs(error) < 0.01;
            }

            public bool SetPosition(float position) {
                if (Blocks.Length == 0)
                    return true;
                var time = Task.CurrentTaskLastRun.TotalSeconds;
                var desiredPos = position;
                var block = Blocks.First();

                var error = !IsPiston(block) ? MathHelper.WrapAngle(desiredPos - Position) : desiredPos - Position;

                var output = (float)Math.Round(Signal(error, time), 3);
                SetSpeed(output);
                return Math.Abs(error) < 0.01;
            }

            public bool SetPosition(Vector3D position, string tune = null) {
                if (Blocks.Length == 0)
                    return true;
                var block = Blocks.First();
                if (IsPiston(block))
                    return true;

                var desiredPos = IsHinge(block)
                    ? VectorToHinge(position, (IMyMotorStator)block)
                    : VectorToRotor(position, (IMyMotorStator)block);

                var error = MathHelper.ToDegrees(MathHelper.WrapAngle(desiredPos - Position));

                var time = Task.CurrentTaskLastRun.TotalSeconds;
                var t = tune?.Split('/').Select(double.Parse).ToArray();
                var output = (float)Math.Round(Signal(error, time, t), 3);
                SetSpeed(output);
                return Math.Abs(error) < 0.01;
            }

            float VectorToHinge(Vector3D v, IMyMotorStator block) {
                var m = block.WorldMatrix;
                var hingeUp = m.Up;
                var proj = Vector3D.Normalize(Vector3D.ProjectOnPlane(ref v, ref hingeUp));
                return (float)Math.Atan2(proj.Dot(m.Forward), proj.Dot(m.Left));
            }

            float VectorToRotor(Vector3D v, IMyMotorStator block) {
                var m = block.WorldMatrix;
                var rotorUp = m.Up;
                var proj = Vector3D.Normalize(Vector3D.ProjectOnPlane(ref v, ref rotorUp));
                return (float)Math.Atan2(proj.Dot(m.Left), proj.Dot(m.Backward));
            }

            // --- Linear-extension (piston) API used by the IK ---
            public IMyExtendedPistonBase Piston =>
                Blocks.FirstOrDefault(b => b is IMyExtendedPistonBase) as IMyExtendedPistonBase;
            public float PistonMin => Piston != null ? Piston.MinLimit : 0f;
            public float PistonMax => Piston != null ? Piston.MaxLimit : 0f;
            public float MaxTravel => Math.Max(0f, PistonMax - PistonMin);
            // Meters the piston is currently extended beyond its fully-retracted limit.
            public float CurrentTravel => Piston != null ? (Piston.CurrentPosition - Piston.MinLimit) : 0f;

            // Drive the piston toward the given absolute position (between MinLimit and MaxLimit).
            public void SetExtension(float target) {
                var p = Piston;
                if (p == null)
                    return;
                var time = Task.CurrentTaskLastRun.TotalSeconds;
                ApplyPistonLimitSoftening(p, (float)Math.Round(Signal(target - p.CurrentPosition, time, PIDTune), 3));
            }

            public void SetSpeed(float speed) {
                foreach (var block in Blocks) {
                    if (block is IMyExtendedPistonBase) {
                        ApplyPistonLimitSoftening(block as IMyExtendedPistonBase, speed);
                        continue;
                    }
                    var rotor = block as IMyMotorStator;
                    rotor.TargetVelocityRPM = speed;
                }
            }

            // Slow the piston near its limits so it does not slam into the stops.
            void ApplyPistonLimitSoftening(IMyExtendedPistonBase piston, float speed) {
                piston.Velocity = speed;
                // NormalizedPosition ranges from 0 (fully retracted) to 1 (fully extended).
                var pos = piston.NormalizedPosition;
                if ((pos > 0.7 && speed > 0) || (pos < 0.3 && speed < 0)) {
                    // Distance to nearest limit: min(pos, 1 - pos). Scale to [0,1] by multiplying by 2.
                    var scale = Math.Min(pos, 1.0 - pos) * 2.0;
                    // Ensure the scale is never negative; clamp to a small epsilon if desired.
                    piston.Velocity = speed * (float)Math.Max(scale, 0.01);
                }
            }

            float MaxVelocity => IsPiston(Blocks.First()) ? 5.0f : 30.0f;
            float Velocity {
                get {
                    var block = Blocks.First();
                    return IsPiston(block) ? (block as IMyExtendedPistonBase).Velocity : (block as IMyMotorStator).TargetVelocityRPM;
                }
            }
            public float Position {
                get {
                    var block = Blocks.First();
                    return IsPiston(block)
                        ? (block as IMyExtendedPistonBase).CurrentPosition
                        : (block as IMyMotorStator).Angle;
                }
            }

            public void SetEnabledAndLock(bool locked) {
                foreach (var block in Blocks) {
                    if (block is IMyMotorStator) {
                        var rotor = block as IMyMotorStator;
                        rotor.RotorLock = locked;
                    }
                    (block as IMyFunctionalBlock).Enabled = !locked;
                }
            }

            bool IsPiston(IMyTerminalBlock block) {
                return block is IMyExtendedPistonBase;
            }

            bool IsHinge(IMyTerminalBlock block) {
                return block is IMyMotorStator && block.BlockDefinition.SubtypeName.Contains("Hinge");
            }
        }
    }
}
