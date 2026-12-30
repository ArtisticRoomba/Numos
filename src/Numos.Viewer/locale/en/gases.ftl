blank-gas-registry = No gases yet.
add-gas-definition = Add gas definition
new-gas-name = Name##new-gas
new-gas-molar-cv = Molar Cv (J/(mol·K))##new-gas
new-gas-molar-cv-error = Molar Cv must be 0 or more.
new-gas-liquid-id = Liquid ID##new-gas
new-gas-liquid-id-tooltip = -1 for none. The built-in stages ignore it.
new-gas-molar-mass = Molar mass (kg/mol)##new-gas
new-gas-molar-mass-tooltip = 0 uses the reference molar mass from the atmosphere settings.
add-gas = Add Gas
gas-id-column = ID
gas-name-column = Name
gas-cv-column = Cv (J/(mol·K))
remove = Remove
gas-components = Components
gas-components-none = No components.
gas-component-add = Add Component
gas-component-remove = Remove Component
gas-removal-tooltip = A standalone mixture, a reaction using this gas, or a chunk holding this or a later gas ID prevents removal.
gas-details = { $name }
    Liquid ID: { $liquid-id }
    Molar mass: { $molar-mass }
disabled = disabled
use-selected-cell = Use Selected Cell
injection-voxel-x = Voxel X##inject
injection-voxel-y = Voxel Y##inject
injection-voxel-z = Voxel Z##inject
move-camera-to-voxel = Frame Voxel
injection-gas = Gas##inject
no-gas-registered = Gas: none
injection-amount = Amount (mol)##inject
injection-temperature = Temperature (K)##inject
inject-gas = Inject Gas##inject-action
ignition-volume = Volume (m³)
ignition-source-tooltip = Starts a flame if the mixture can burn at this temperature, even in cold gas. Lasts until the next reaction pass.
ignition-positive-temperature-volume-required = Ignition temperature and volume must be greater than zero.

message-project-add-gas = Added gas { $name } with ID { $id }.
message-project-remove-gas = Removed gas { $name }.
message-project-inject-gas-not-selected = No gas selected for injection.
message-project-inject-gas = Injected { $moles } mol of { $name } at ({ $pos }).
message-project-inject-gas-failed = Could not inject gas: { $message }
message-project-ignition-queued = Queued ignition at { $temperature } K with a source volume of { $volume } m³ for voxel ({ $pos }) of chunk { $chunk }.
message-project-ignite-source-skipped = Ignition skipped. Only air voxels can receive an ignition source.

simulation-new-gas-name = New Gas
message-gas-component-set = { $gas }: { $field } set to { $value }.
message-gas-component-added = Added { $component } to { $gas }.
message-gas-component-removed = Removed { $component } from { $gas }.

# Gas component sections and members, keyed like the configuration members in atmos_config.ftl with the
# gas-component- prefix.
gas-component-numos_gas_transport = Gas transport
gas-component-numos_gas_transport-diffusion-coefficient = Diffusion coefficient
    .tooltip = Effective diffusivity at the global temperature and the saturation reference pressure. 0 turns diffusion off.
gas-component-numos_gas_transport-thermal-conductivity = Thermal conductivity
    .tooltip = At 300 K. Used for the flame speed. 0 uses the gas reactions default.
gas-component-numos_gas_phase-change = Phase change
gas-component-numos_gas_phase-change-boiling-point = Boiling point
    .tooltip = At the saturation reference pressure.
gas-component-numos_gas_phase-change-condensation-enabled = Condensation
    .tooltip = Needs a boiling point and a vaporization enthalpy above 0.
gas-component-numos_gas_phase-change-molar-enthalpy-of-vaporization = Vaporization enthalpy
    .tooltip = Sets how the boiling point shifts with pressure and how much heat condensing releases.
