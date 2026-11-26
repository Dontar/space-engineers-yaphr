using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Sandbox.ModAPI.Ingame;
using VRage.Game;
using VRageMath;

namespace IngameScript
{
    partial class Program : MyGridProgram
    {
        // --- CONFIGURATION ---
        const float TOLERANCE = 0.6f; // How close to the target is "good enough" (in meters)
        const int MAX_ITERATIONS = 10; // Max loops per tick to respect the game's instruction limit

        // --- INTERNAL VARIABLES ---
        // Store all joint blocks (rotors and pistons) in a single list for IK processing.
        List<PistonMotorWrapper> Joints => Memo.Of("IK_Joints", Sections, () => {
            var unsortedBlocks = Sections.Where(d => d.KeepAlignedTo == "None").ToList();
            if (unsortedBlocks.Count > 0) {
                // Sort the joints chronologically from base to tip by grid hierarchy
                return SortMechanicalChain(unsortedBlocks);
            }
            return new List<PistonMotorWrapper>();
        });
        List<Vector3D> jointPositions = new List<Vector3D>();
        // Length of each link with the current piston extension already applied.
        List<double> effectiveLengths = new List<double>();
        // Rest geometry of each link with the piston fully retracted (measured once, kept constant).
        List<double> restLengths = new List<double>();
        // Target extension (meters of travel from fully retracted) for the piston on each non-tip joint.
        List<float> targetExtensions = new List<float>();

        Vector3D targetPos = new Vector3D(0, 0, 0);

        // IMyChatBroadcastControllerComponent Radio => Memo.Of("Radio", 100, () => {
        //     var block = Util.GetBlocks<IMyBroadcastControllerBlock>().FirstOrDefault();
        //     if (block == null)
        //         throw new Exception("Could not find BroadcastController block");

        //     IMyChatBroadcastControllerComponent radio;
        //     if (!block.Components.TryGet(out radio)) {
        //         throw new Exception("Could not find BroadcastController Component");
        //     }

        //     return radio;
        // });

        public IEnumerable InverseKinematicTask() {
            if (Joints.Count < 2) {
                Util.Echo("No blocks found", true);
                yield break;
            }

            targetPos = Joints.Last().GetPosition();

            while (true) {
                var Head = Joints.Last();
                var Base = Joints.First();
                foreach (var descriptor in Sections.Where(w => w.KeepAlignedTo != "None")) {
                    OrientationAlign(descriptor);
                }

                // Update target position from user input using controller
                var moveDelta = GetControllerVector(Base.Block.WorldMatrix);
                var currentPos = Head.GetPosition();
                if (!Vector3D.IsZero(moveDelta) && Vector3D.Distance(currentPos, targetPos) < 1) {
                    targetPos += moveDelta * 0.2f;
                }
                Head.Block.CustomData = ToGPS(targetPos, "Target");

                // Gather current positions for all IK joints
                PopulateChainData();

                // Step 1: Choose piston travel so the straightened chain can reach the target.
                SolveExtensions();
                for (int i = 0; i < effectiveLengths.Count; i++)
                    effectiveLengths[i] = restLengths[i] + targetExtensions[i];

                // Step 2: Run FABRIK iteration loops
                Vector3D baseAnchor = jointPositions[0];
                double totalLength = effectiveLengths.Sum();

                // Check if target is out of reach
                if (Vector3D.Distance(baseAnchor, targetPos) > totalLength) {
                    // Direct extension toward target
                    Vector3D dir = Vector3D.Normalize(targetPos - baseAnchor);
                    for (int i = 0; i < jointPositions.Count - 1; i++) {
                        jointPositions[i + 1] = jointPositions[i] + (dir * effectiveLengths[i]);
                    }
                }
                else {
                    // Target is reachable, perform iterative FABRIK adjustments
                    int iterations = 0;
                    while (Vector3D.Distance(jointPositions[jointPositions.Count - 1], targetPos) > TOLERANCE && iterations < MAX_ITERATIONS) {
                        ForwardPass();
                        BackwardPass(baseAnchor);
                        iterations++;
                    }
                }

                // Step 3: Apply calculated targets to physical rotors and piston extensions.
                ApplyAnglesToRotors();
                ApplyExtensionsToPistons();
                yield return null;
            }
        }

        string ToGPS(Vector3D v, string name, string color = "#75C9F1") {
            return $"GPS:{name}:{v.X}:{v.Y}:{v.Z}:{color}:";
        }

        IMyChatBroadcastControllerComponent Radio => Memo.Of("alabala", 5, () => {
            IMyChatBroadcastControllerComponent comp = null;
            var block = Util.GetBlocks<IMyBroadcastControllerBlock>().FirstOrDefault();
            block?.Components.TryGet(out comp);
            return comp;
        });

        Vector3D GetControllerVector(MatrixD @ref) {
            var controller = Controllers.FirstOrDefault(c => c.IsUnderControl);
            if (controller == null) {
                return Vector3D.Zero;
            }
            var move = controller.MoveIndicator;
            return @ref.Up * move.Y + @ref.Left * -move.X + @ref.Forward * -move.Z;
        }

        void PopulateChainData() {
            jointPositions.Clear();
            effectiveLengths.Clear();
            targetExtensions.Clear();

            // The base position is the start of the chain.
            foreach (var joint in Joints) {
                jointPositions.Add(joint.GetPosition());
            }

            // Rest lengths are the fixed geometry of each link with its piston fully
            // retracted. They are measured as the measured link distance minus the
            // current piston travel, and held constant (only re-measured if the chain
            // length changes) so FABRIK never re-derives geometry from itself.
            if (restLengths.Count != jointPositions.Count - 1) {
                restLengths.Clear();
                for (int i = 0; i < jointPositions.Count - 1; i++) {
                    restLengths.Add(Vector3D.Distance(jointPositions[i], jointPositions[i + 1]) - Joints[i].CurrentTravel);
                }
            }

            for (int i = 0; i < jointPositions.Count - 1; i++) {
                // Current effective link length = rest geometry + current piston travel.
                effectiveLengths.Add(restLengths[i] + Joints[i].CurrentTravel);
            }
        }

        void ForwardPass() {
            // Force tip to the target position
            jointPositions[jointPositions.Count - 1] = targetPos;

            // Drag remaining points forward from tip to base
            for (int i = jointPositions.Count - 2; i >= 0; i--) {
                Vector3D direction = Vector3D.Normalize(jointPositions[i] - jointPositions[i + 1]);
                jointPositions[i] = jointPositions[i + 1] + (direction * effectiveLengths[i]);
            }
        }

        void BackwardPass(Vector3D baseAnchor) {
            // Snap base back to the actual physical anchor point
            jointPositions[0] = baseAnchor;

            // Drag remaining points backward from base to tip
            for (int i = 0; i < jointPositions.Count - 1; i++) {
                Vector3D direction = Vector3D.Normalize(jointPositions[i + 1] - jointPositions[i]);
                jointPositions[i + 1] = jointPositions[i] + (direction * effectiveLengths[i]);
            }
        }
        // Compute the piston travel for every non-tip link so the chain's total reach
        // matches the distance from the base to the target. Tip-first allocation keeps the
        // tip closest to the target while the base stays near its rest.
        void SolveExtensions() {
            targetExtensions.Clear();
            for (int i = 0; i < Joints.Count - 1; i++)
                targetExtensions.Add(0f);

            double restReach = restLengths.Sum();
            double maxReach = restReach + Joints.Skip(Joints.Count - 1).Sum(j => j.MaxTravel);

            // The "links" that can extend are joints 0..(n-2) (each non-tip joint).
            double reach = Vector3D.Distance(jointPositions[0], targetPos);
            double extra;

            if (reach < restReach) {
                // Short of minimum reach: everything retracted.
                extra = 0;
            }
            else if (reach > maxReach) {
                // Beyond maximum reach: everything fully extended.
                for (int i = 0; i < Joints.Count - 1; i++)
                    targetExtensions[i] = Joints[i].MaxTravel;
                return;
            }
            else {
                extra = reach - restReach;
                // Distribute the extra reach to the tip-side links first (the last joint
                // is the tip and has the most leverage).
                for (int i = Joints.Count - 2; i >= 0; i--) {
                    double take = Math.Min(extra, Joints[i].MaxTravel);
                    targetExtensions[i] = (float)take;
                    extra -= take;
                    if (extra <= 0f)
                        break;
                }
            }
        }
        void ApplyAnglesToRotors() {
            // Only the n-1 non-tip joints have a motor that aims at a next joint.
            for (int i = 0; i < Joints.Count - 1; i++) {
                var joint = Joints[i];

                // Calculate the vector pointing to the next intended joint position.
                Vector3D targetVector = jointPositions[i + 1] - jointPositions[i];
                joint.SetPosition(targetVector);
            }
        }

        // Drive each non-tip joint's piston toward the solved travel (min limit + travel).
        void ApplyExtensionsToPistons() {
            for (int i = 0; i < Joints.Count - 1; i++) {
                var joint = Joints[i];
                if (joint.Piston != null && joint.MaxTravel > 0f) {
                    float targetPosition = joint.PistonMin + targetExtensions[i];
                    joint.SetExtension(targetPosition);
                }
            }
        }

        List<PistonMotorWrapper> SortMechanicalChain(List<PistonMotorWrapper> unsorted) {
            var sorted = new List<PistonMotorWrapper>();

            // 1. Find the absolute base rotor.
            // The base rotor's CubeGrid will NOT match any other rotor's TopGrid in our collection.

            var baseBlock = unsorted.FirstOrDefault(b => !unsorted.Any(o => o.Blocks[0].TopGrid == b.Blocks[0].CubeGrid));

            sorted.Add(baseBlock);
            unsorted.Remove(baseBlock);

            // 2. Chain outward from the base, finding the next rotor attached to the current rotor's top grid [1, 2]
            var current = baseBlock;
            while (unsorted.Count > 0) {
                PistonMotorWrapper next = null;
                foreach (var r in unsorted) {
                    // Check if this rotor sits on the subgrid spun by the current rotor [1, 2]
                    if (r.CubeGrid == current.TopGrid) {
                        next = r;
                        break;
                    }
                }

                if (next != null) {
                    sorted.Add(next);
                    unsorted.Remove(next);
                    current = next;
                }
                else {
                    // If the subgrid chain breaks unexpectedly, dump the rest to avoid an infinite loop
                    // sorted.AddRange(unsorted);
                    break;
                }
            }

            return sorted;
        }

    }
}