# PhysicsWorld Operator

## Overview
Simulates rigid bodies with BepuPhysics and outputs their poses as a point buffer.

Time advances at a fixed rate, render poses are interpolated between the last two steps, and a timeline jump or rewind rebuilds the simulation. Bodies and joints are declared by [RigidBody] and [RigidJoint]; this world is the only stateful part of the system.

AKA: physics, bepu, rigid body dynamics, collisions, simulation

Tips
- Draw the output with [DrawMeshAtPoints] or [DrawPoints].
- A timeline change of more than half a second restarts the simulation, so scrub with care.
- IncludeStatics also writes static bodies such as the ground into the output.

## Inputs
- **PhysicsBody Bodies** - Body operators to simulate. Connect RigidBody outputs here.
- **PhysicsJoint Joints** - Joint operators connecting pairs of bodies.
- **PhysicsForce Forces** - Force operators acting on the dynamic bodies. Connect RigidForce outputs here.
- **Vector3 Gravity** - World gravity in units per second squared. (default: `new Vector3(0f, -9.81f, 0f)`)
- **float FixedRate** - Physics steps per second. The render rate never feeds the solver. (default: `60f`)
- **int Substeps** - Solver substeps per step. More substeps make stacks and joints stiffer. (default: `2`)
- **int SolverIterations** - Velocity iterations per substep. (default: `4`)
- **float TimeScale** - Multiplier on the timeline delta. 0 freezes, 2 runs at double speed. (default: `1f`)
- **bool Interpolate** - Blend poses between fixed steps so motion stays smooth above the physics rate. (default: `true`)
- **bool IncludeStatics** - Also write static bodies into the Point buffer. Usually the ground is not part of the simulation output. (default: `false`)
- **bool Multithreaded** - Spread collision and solving over worker threads. Disable to make stepping reproducible on one thread. (default: `true`)
- **bool Deterministic** - Ask Bepu for deterministic scheduling, so the same graph and thread count replay identically. (default: `false`)
- **float ContactStiffness** - Spring frequency of contacts in Hz. Higher is harder and less forgiving. (default: `30f`)
- **bool Reset** - Rebuild the simulation from the body descriptions on the rising edge.
- **bool Paused** - Freeze simulation time while still updating the output.
- **int MaxContacts** - Length of the Contacts buffer. When more impacts happen in one frame the strongest are kept. 0 turns the output off. (default: `64`)
- **float ContactSpeed** - Closing speed in units per second from which an impact is reported in Contacts. Raise it to keep only hard hits. (default: `1f`)

## Outputs
- **BufferWithViews OutBuffer**
- **int BodyCount**
- **float SimTime**
- **BufferWithViews Contacts**
- **int ContactCount**

## Related
`DrawMeshAtPoints`, `DrawPoints`, `RigidBody`, `RigidJoint`
