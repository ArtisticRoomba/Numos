using Numos.CoreSim;
using Numos.CoreSim.State;

namespace Numos.Solvers.GasReactions;

public readonly partial record struct LinearGasReaction
{
    /// <summary>
    ///     Multiplies a linear reaction's rate by a piecewise-linear function of one gas's concentration.
    /// </summary>
    /// <param name="Gas">The gas whose concentration determines the factor.</param>
    /// <param name="LowMolarityBound">Gas concentration at the line's low endpoint, in mol/m³.</param>
    /// <param name="HighMolarityBound">Gas concentration at the line's high endpoint, in mol/m³.</param>
    /// <param name="LowMolaritySpeed">Factor at <paramref name="LowMolarityBound" />.</param>
    /// <param name="HighMolaritySpeed">Factor at <paramref name="HighMolarityBound" />.</param>
    /// <param name="LowStrict">
    ///     Whether the factor is zero past the low endpoint, away from the high endpoint.
    /// </param>
    /// <param name="HighStrict">
    ///     Whether the factor is zero past the high endpoint, away from the low endpoint.
    /// </param>
    /// <remarks>
    ///     The built-in reaction solver evaluates this against the voxel's concentration of <paramref name="Gas" />
    ///     in mol/m³ (moles divided by the voxel's gas volume), and skips the reaction for that voxel
    ///     when the factor is zero, negative, or not a normal float.
    /// </remarks>
    public readonly partial record struct LinearSpeedFactor(
        GasProperties Gas,
        float LowMolarityBound,
        float HighMolarityBound,
        float LowMolaritySpeed,
        float HighMolaritySpeed,
        bool LowStrict,
        bool HighStrict)
    {
        /// <summary>
        ///     Gets the gas whose concentration determines the factor.
        /// </summary>
        [NumosSerialize]
        public GasProperties Gas { get; } = Gas;

        /// <summary>
        ///     Gets the gas concentration at the line's low endpoint, in mol/m³.
        /// </summary>
        [NumosSerialize]
        public float LowMolarityBound { get; init; } = LowMolarityBound;

        /// <summary>
        ///     Gets the gas concentration at the line's high endpoint, in mol/m³.
        /// </summary>
        [NumosSerialize]
        public float HighMolarityBound { get; } = HighMolarityBound;

        /// <summary>
        ///     Gets the factor at <see cref="LowMolarityBound" />.
        /// </summary>
        [NumosSerialize]
        public float LowMolaritySpeed { get; init; } = LowMolaritySpeed;

        /// <summary>
        ///     Gets the factor at <see cref="HighMolarityBound" />.
        /// </summary>
        [NumosSerialize]
        public float HighMolaritySpeed { get; } = HighMolaritySpeed;

        /// <summary>
        ///     Gets whether the factor is zero past the low endpoint, away from the high endpoint.
        /// </summary>
        [NumosSerialize]
        public bool LowStrict { get; } = LowStrict;

        /// <summary>
        ///     Gets whether the factor is zero past the high endpoint, away from the low endpoint.
        /// </summary>
        [NumosSerialize]
        public bool HighStrict { get; } = HighStrict;

        private float BoundaryRange { get; } = HighMolarityBound - LowMolarityBound;

        private float FactorRange { get; } = HighMolaritySpeed - LowMolaritySpeed;

        internal (int, int, int, int, bool, bool) OrderKey => (
            BitConverter.SingleToInt32Bits(LowMolarityBound), BitConverter.SingleToInt32Bits(HighMolarityBound),
            BitConverter.SingleToInt32Bits(LowMolaritySpeed), BitConverter.SingleToInt32Bits(HighMolaritySpeed), LowStrict, HighStrict);

        /// <summary>
        ///     Evaluates the factor at the specified gas concentration.
        /// </summary>
        /// <param name="molarity">Concentration of <see cref="Gas" />, in mol/m³.</param>
        /// <returns>The rate multiplier, or zero outside a strict bound.</returns>
        public float GetFactor(float molarity)
        {
            return EvalLinear(
                molarity,
                BoundaryRange,
                LowMolarityBound,
                LowStrict,
                HighStrict,
                LowMolaritySpeed,
                FactorRange);
        }
    }
}
