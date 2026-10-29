using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Sandbox.ModAPI.Ingame;
using VRageMath;

namespace IngameScript
{
    partial class Program : MyGridProgram
    {
        // --- CONFIGURATION ---
        const float TOLERANCE = 0.05f; // How close to the target is "good enough" (in meters)
        const int MAX_ITERATIONS = 10; // Max loops per tick to respect the game's instruction limit

        // --- INTERNAL VARIABLES ---
        // Store all joint blocks (rotors and pistons) in a single list for IK processing.
        List<PistonMotorWrapper> joints = null;
        List<Vector3D> jointPositions = new List<Vector3D>();

        // Rigid offset vectors relative to each block's matrix
        List<Vector3D> rigidLocalOffsets = new List<Vector3D>();
        List<double> pistonMinLimits = new List<double>();
        List<double> pistonMaxLimits = new List<double>();

        Vector3D targetPos = new Vector3D(0, 0, 0);

        public IEnumerable InverseKinematicTask() {
            if (!Init()) {
                yield break;
            }

            var Head = joints.LastOrDefault();
            targetPos = Head.GetPosition();

            while (true) {
                // Update position from user input using controller
                // Update position from user input using controller if available
                var controller = Controllers.FirstOrDefault(c => c.IsUnderControl);
                if (controller != null) {
                    var moveDelta = controller.MoveIndicator;
                    var worldMoveDelta = Vector3D.TransformNormal(new Vector3D(moveDelta.X, moveDelta.Y, -moveDelta.Z), controller.WorldMatrix);
                    targetPos += worldMoveDelta * 0.2f;
                }

                // Step 1: Gather current positions and calculate bone lengths
                // Read current physical positions
                jointPositions.Clear();
                foreach (var block in joints) {
                    jointPositions.Add(block.GetPosition());
                }
                // Add the current tip position
                var last = joints.Last().Block;
                jointPositions.Add(last is IMyPistonBase ? last.Top.GetPosition() : last.GetPosition() + (last.WorldMatrix.Up * 2.0));

                Vector3D baseAnchor = jointPositions[0];

                int iterations = 0;
                while (Vector3D.Distance(jointPositions[jointPositions.Count - 1], targetPos) > TOLERANCE && iterations < MAX_ITERATIONS) {
                    ForwardPass();
                    BackwardPass(baseAnchor);
                    iterations++;
                }

                ApplyToPhysicalBlocks();
                yield return null;
            }

        }

        void ForwardPass() {
            jointPositions[jointPositions.Count - 1] = targetPos;

            for (int i = joints.Count - 1; i >= 0; i--) {
                var block = joints[i].Block;
                Vector3D nextPos = jointPositions[i + 1];

                if (block is IMyPistonBase) {
                    // Reconstruct the rigid offset backward from the target nextPos
                    Vector3D globalRigidOffset = Vector3D.TransformNormal(rigidLocalOffsets[i], block.WorldMatrix);
                    Vector3D targetPistonHead = nextPos - globalRigidOffset;

                    Vector3D pistonDirection = block.WorldMatrix.Up;
                    Vector3D basePos = jointPositions[i];

                    // Calculate how far the piston needs to extend along its tracking axis
                    double projectedExtension = Vector3D.Dot(targetPistonHead - basePos, pistonDirection) - 1.0; // 1.0m small grid base offset
                    projectedExtension = Math.Max(pistonMinLimits[i], Math.Min(pistonMaxLimits[i], projectedExtension));

                    // Set the corrected parent position based on clamped extension
                    jointPositions[i] = targetPistonHead - (pistonDirection * (projectedExtension + 1.0));
                }
                else {
                    // For rigid joints (rotors/hinges), account for dynamic rotation if applicable
                    Vector3D globalRigidOffset;
                    var rotor = block as IMyMotorStator;
                    if (rotor != null) {
                        // Apply current rotor angle to the local offset
                        var rotMatrix = MatrixD.CreateFromAxisAngle(rotor.WorldMatrix.Up, rotor.Angle);
                        var rotatedLocal = Vector3D.TransformNormal(rigidLocalOffsets[i], rotMatrix);
                        globalRigidOffset = Vector3D.TransformNormal(rotatedLocal, block.WorldMatrix);
                    }
                    else {
                        globalRigidOffset = Vector3D.TransformNormal(rigidLocalOffsets[i], block.WorldMatrix);
                    }
                    jointPositions[i] = nextPos - globalRigidOffset;
                }
            }
        }

        void BackwardPass(Vector3D baseAnchor) {
            jointPositions[0] = baseAnchor;

            for (int i = 0; i < joints.Count; i++) {
                var block = joints[i].Block;
                Vector3D currentPos = jointPositions[i];

                if (block is IMyPistonBase) {
                    Vector3D pistonDirection = block.WorldMatrix.Up;
                    Vector3D targetPistonHead = jointPositions[i + 1] - Vector3D.TransformNormal(rigidLocalOffsets[i], block.WorldMatrix);

                    double projectedExtension = Vector3D.Dot(targetPistonHead - currentPos, pistonDirection) - 1.0;
                    projectedExtension = Math.Max(pistonMinLimits[i], Math.Min(pistonMaxLimits[i], projectedExtension));

                    // Update the next position taking clamped extension into account
                    Vector3D truePistonHead = currentPos + (pistonDirection * (projectedExtension + 1.0));
                    jointPositions[i + 1] = truePistonHead + Vector3D.TransformNormal(rigidLocalOffsets[i], block.WorldMatrix);
                }
                else {
                    // For rotors/hinges, account for dynamic rotation if applicable
                    Vector3D globalRigidOffset;
                    var rotor = block as IMyMotorStator;
                    if (rotor != null) {
                        var rotMatrix = MatrixD.CreateFromAxisAngle(rotor.WorldMatrix.Up, rotor.Angle);
                        var rotatedLocal = Vector3D.TransformNormal(rigidLocalOffsets[i], rotMatrix);
                        globalRigidOffset = Vector3D.TransformNormal(rotatedLocal, block.WorldMatrix);
                    }
                    else {
                        globalRigidOffset = Vector3D.TransformNormal(rigidLocalOffsets[i], block.WorldMatrix);
                    }
                    jointPositions[i + 1] = currentPos + globalRigidOffset;
                }
            }
        }

        void ApplyToPhysicalBlocks() {
            for (int i = 0; i < joints.Count; i++) {
                var joint = joints[i];

                // Calculate the vector pointing to the next iIMyPistonBasentended joint position
                Vector3D targetVector = jointPositions[i + 1] - joint.GetPosition();

                if (joint is IMyPistonBase) {
                    var piston = joint.Block as IMyPistonBase;
                    // For pistons, compute desired extension along the local Up axis.
                    Vector3D localTarget = Vector3D.TransformNormal(targetVector, MatrixD.Transpose(piston.WorldMatrix));
                    var desiredExtension = MathHelper.Clamp(localTarget.Y, piston.MinLimit, piston.MaxLimit);
                    var velocity = (desiredExtension - piston.CurrentPosition) * 2.0f;
                    joint.SetSpeed((float)velocity);
                }
                else {
                    joint.SetPosition(targetVector);
                }
            }

        }

        public bool Init() {
            var unsortedBlocks = Util.GetGroup<IMyMechanicalConnectionBlock>(craneGroup, b => !(b is IMyMotorSuspension))
                .GroupBy(b => b.CubeGrid)
                .Select(g => new PistonMotorWrapper(g.ToArray()))
                .ToList();
            if (unsortedBlocks.Count > 0) {
                // Sort the joints chronologically from base to tip by grid hierarchy
                joints = SortMechanicalChain(unsortedBlocks);
                CalculateRigidOffsets();
            }
            return unsortedBlocks.Count > 0;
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

        // Run ONCE at startup to capture the exact distance created by armor blocks
        void CalculateRigidOffsets() {
            rigidLocalOffsets.Clear();
            pistonMinLimits.Clear();
            pistonMaxLimits.Clear();

            for (int i = 0; i < joints.Count; i++) {
                var currentBlock = joints[i].Block;
                Vector3D nextJointBase;

                if (i < joints.Count - 1) {
                    nextJointBase = joints[i + 1].GetPosition();
                }
                else {
                    // For the absolute tip, assume a tool extending 2 meters past the last joint's top part
                    if (currentBlock is IMyPistonBase)
                        nextJointBase = ((IMyPistonBase)currentBlock).Top.GetPosition();
                    else
                        nextJointBase = currentBlock.GetPosition() + (currentBlock.WorldMatrix.Up * 2.0);
                }

                if (currentBlock is IMyPistonBase) {
                    var piston = (IMyPistonBase)currentBlock;
                    // Get the position of the next block relative to the MOVING head, not the static base
                    Vector3D worldOffsetFromHead = nextJointBase - piston.Top.GetPosition();
                    // Convert to the moving head's local coordinate space
                    rigidLocalOffsets.Add(Vector3D.TransformNormal(worldOffsetFromHead, MatrixD.Transpose(piston.Top.WorldMatrix)));

                    pistonMinLimits.Add(piston.MinLimit);
                    pistonMaxLimits.Add(piston.MaxLimit);
                }
                else {
                    // For rotors/hinges, the next block is relative to the rotor's top matrix
                    var rotor = (IMyMotorStator)currentBlock;

                    // Note: Space Engineers API doesn't expose TopMatrix directly, so we derive it from WorldMatrix orientation
                    Vector3D worldOffsetFromBase = nextJointBase - rotor.GetPosition();
                    rigidLocalOffsets.Add(Vector3D.TransformNormal(worldOffsetFromBase, MatrixD.Transpose(rotor.WorldMatrix)));

                    pistonMinLimits.Add(0); // Dummy values for non-pistons
                    pistonMaxLimits.Add(0);
                }
            }
        }
    }
}