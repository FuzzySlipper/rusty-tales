using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Sdk;

namespace RustyTales.Core.Characters;

/// <summary>
/// Where a character stands by itself, or a party that travels together. Someone who travels with a party or in an authored or spawned tactics body has none of their
/// own: <see cref="Domains.Whereabouts"/> says where anyone is, however they travel.
/// </summary>
/// <param name="Point">The exact place in a continuous area; null stands it in the middle of the cell, on the ground.</param>
public sealed record CharacterPosition(Definition Area, int X, int Y, Facing? Facing = null, SpatialVec3? Point = null);
