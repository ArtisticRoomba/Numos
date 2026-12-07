tick-rate-description = Ticks per second of simulated time. The rate is set when the project is created.
tick-rate-error = The tick rate must be a multiple of 20 from 20 to 100000.
reset-configuration-success = Reset every AtmosConfig setting to the library defaults.
reset-configuration-failure = Could not reset the settings: { $reason }
config-field-set-feedback = {$field} set to {$value}.
config-field-apply-error = Could not apply {$field}: {$error}
config-member-range = Range: { $range }
config-range-at-least = at least { $value }
config-range-above = above { $value }
config-range-at-most = at most { $value }
config-range-below = below { $value }
config-range-between = { $low } and { $high }
config-range-finite = a finite number
config-field-range-error = { $field } must be { $range }.
config-field-parse-error = { $field }: '{ $text }' is not a valid number.
config-item-count =
    { $count ->
        [one] { $count } item
       *[other] { $count } items
    }
config-section-reset = Reset
config-section-reset-tooltip = Removes this configuration from the project, so the stages that read it use their defaults.
config-section-reset-feedback = Reset { $section } to its defaults.
config-section-no-members = No configuration type is registered under { $key }.

# Configuration sections and members. The key rule is ConfigLabels.GetMemberKey in Ui/ConfigLabels.cs: config-,
# the configuration key with / turned to _ and each other character a message id cannot hold turned to -, then -
# and the member name in kebab case.
config-atmos = AtmosConfig
config-atmos-gas-registry = Gas registry
config-atmos-global-temperature = Global temperature
config-atmos-default-temperature-fallback = Default temperature fallback
config-atmos-default-molar-heat-capacity-at-constant-volume = Default molar Cv
config-atmos-voxel-volume = Voxel volume
config-atmos-saturation-reference-pressure = Saturation reference pressure
config-atmos-reference-molar-mass = Reference molar mass
config-atmos-random-seed = Random seed

config-numos_gas-transport = Gas transport
config-numos_gas-transport-sleep-delay = Sleep delay
config-numos_gas-transport-sleep-epsilon = Sleep epsilon
config-numos_gas-transport-bulk-flow-coefficient = Bulk flow coefficient
config-numos_gas-transport-default-diffusion-coefficient = Default diffusion coefficient
config-numos_gas-transport-vacuum-threshold = Vacuum threshold
config-numos_gas-transport-default-link-area-fraction = Default link area fraction

config-numos_thermal = Thermal
config-numos_thermal-thermal-conductance = Thermal conductance
config-numos_thermal-condensation-rate-factor = Condensation rate factor

config-numos_gas-reactions = Gas reactions
config-numos_gas-reactions-linear-reactions = Linear reactions
config-numos_gas-reactions-standard-reactions = Standard reactions
config-numos_gas-reactions-flame-speed-scale = Flame speed scale
config-numos_gas-reactions-minimum-flame-speed = Minimum flame speed
config-numos_gas-reactions-ignition-transfer-enabled = Ignition transfer
config-numos_gas-reactions-transfer-seed-fraction = Transfer seed fraction
config-numos_gas-reactions-default-thermal-conductivity = Default thermal conductivity

config-numos_euler-flow = Euler flow
config-numos_euler-flow-courant-number = Courant number
config-numos_euler-flow-max-substeps-per-second = Max substeps per second
config-numos_euler-flow-settle-period = Settle period
config-numos_euler-flow-velocity-floor = Velocity floor
config-numos_euler-flow-sleep-speed = Sleep speed
config-numos_euler-flow-max-velocity = Max velocity
config-numos_euler-flow-wake-pressure-delta = Wake pressure delta
config-numos_euler-flow-all-mach-correction = All-Mach correction
config-numos_euler-flow-reconstruction = Reconstruction
config-numos_euler-flow-momentum-damping = Momentum damping
config-numos_euler-flow-max-sound-speed-reduction = Max sound-speed reduction
config-numos_euler-flow-full-speed-pressure-jump = Full-speed pressure jump
config-numos_euler-flow-full-speed-velocity = Full-speed velocity
