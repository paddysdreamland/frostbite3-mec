// No "global using Sandbox" here, unlike the official mounts: the Frostbite readers use
// System.Numerics vectors, and only the files directly under Code/MirrorsEdgeCatalyst talk to s&box:
// Formats, ShaderLift and MirrorsEdgeCatalyst/Data stay plain .NET, so the Probe and the tools can run them.
global using System.Collections.Generic;
global using System.Linq;
global using System.Threading.Tasks;
