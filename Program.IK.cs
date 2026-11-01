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
        List<PistonMotorWrapper> joints = new List<PistonMotorWrapper>();
        List<Vector3D> jointPositions = new List<Vector3D>();
        List<double> boneLengths = new List<double>();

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
            if (!Init()) {
                Util.Echo("No blocks found", true);
                yield break;
            }

            var Head = joints.Last();
            var Base = joints.First();
            targetPos = Head.GetPosition();

            while (true) {
                // Update target position from user input using controller
                var moveDelta = GetControllerVector(Base.Block.WorldMatrix);
                if (!Vector3D.IsZero(moveDelta)) {
                    targetPos += moveDelta * 0.2f;
                    Head.Block.CustomData = ToGPS(targetPos, "Target");
                }

                // Gather current positions for all IK joints
                PopulateChainData();

                // Step 2: Run FABRIK iteration loops
                Vector3D baseAnchor = jointPositions[0];
                double totalLength = 0;
                foreach (var len in boneLengths)
                    totalLength += len;

                // Check if target is out of reach
                if (Vector3D.Distance(baseAnchor, targetPos) > totalLength) {
                    // Direct extension toward target
                    Vector3D dir = Vector3D.Normalize(targetPos - baseAnchor);
                    for (int i = 0; i < jointPositions.Count - 1; i++) {
                        jointPositions[i + 1] = jointPositions[i] + (dir * boneLengths[i]);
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

                // Step 3: Apply calculated targets to your physical rotors
                ApplyAnglesToRotors();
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

        public bool Init() {
            var unsortedBlocks = Util.GetGroup<IMyMechanicalConnectionBlock>(craneGroup, b => !(b is IMyMotorSuspension))
                .GroupBy(b => b.CubeGrid)
                .Select(g => {
                    var wrapper = new PistonMotorWrapper(g.ToArray());
                    wrapper.Tune(new[] { 0d, 0.5d, 0d, 2d });
                    return wrapper;
                })
                .ToList();
            if (unsortedBlocks.Count > 0) {
                // Sort the joints chronologically from base to tip by grid hierarchy
                joints = SortMechanicalChain(unsortedBlocks);
            }
            return (joints?.Count ?? 0) > 0;
        }

        void PopulateChainData() {
            jointPositions.Clear();
            boneLengths.Clear();

            // The base position is the start of the chain
            foreach (var joint in joints) {
                jointPositions.Add(joint.GetPosition());
            }

            // Calculate fixed lengths between joints
            for (int i = 0; i < jointPositions.Count - 1; i++) {
                boneLengths.Add(Vector3D.Distance(jointPositions[i], jointPositions[i + 1]));
            }
        }

        void ForwardPass() {
            // Force tip to the target position
            jointPositions[jointPositions.Count - 1] = targetPos;

            // Drag remaining points forward from tip to base
            for (int i = jointPositions.Count - 2; i >= 0; i--) {
                Vector3D direction = Vector3D.Normalize(jointPositions[i] - jointPositions[i + 1]);
                jointPositions[i] = jointPositions[i + 1] + (direction * boneLengths[i]);
            }
        }

        void BackwardPass(Vector3D baseAnchor) {
            // Snap base back to the actual physical anchor point
            jointPositions[0] = baseAnchor;

            // Drag remaining points backward from base to tip
            for (int i = 0; i < jointPositions.Count - 1; i++) {
                Vector3D direction = Vector3D.Normalize(jointPositions[i + 1] - jointPositions[i]);
                jointPositions[i + 1] = jointPositions[i] + (direction * boneLengths[i]);
            }
        }

        void ApplyAnglesToRotors() {
            for (int i = 0; i < joints.Count; i++) {
                var rotor = joints[i];

                // Calculate the vector pointing to the next intended joint position
                Vector3D targetVector = jointPositions[i + 1] - jointPositions[i];
                rotor.SetPosition(targetVector);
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