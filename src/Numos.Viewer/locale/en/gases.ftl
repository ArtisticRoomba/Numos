blank-gas-registry = Blank gas registry. Add a gas before injecting.
add-gas-definition = Add gas definition
new-gas-name = Name##new-gas
new-gas-molar-cv = Molar Cv (J/(mol·K))##new-gas
new-gas-molar-cv-error = The molar Cv must be a finite number of at least 0.
new-gas-liquid-id = Liquid ID##new-gas
new-gas-liquid-id-tooltip = Reserved for a custom liquid integration; the built-in solver ignores it. -1 is the Viewer's placeholder for no liquid.
new-gas-molar-mass = Molar mass (kg/mol)##new-gas
new-gas-molar-mass-tooltip = Mass of one mole of this gas. 0 means unknown, so the gas weighs the configured reference molar mass.
add-gas = Add Gas
gas-id-column = ID
gas-name-column = Name
gas-cv-column = Cv (J/(mol·K))
remove = Remove
gas-components = Components
gas-components-none = No components.
gas-component-add = Add Component
gas-component-remove = Remove Component
gas-removal-tooltip = Removal is allowed while no stored chunk gas IDs would be shifted.
gas-details = { $name }
    Liquid ID: { $liquid-id }
    Molar mass: { $molar-mass }
enabled = enabled
disabled = disabled
use-selected-cell = Use Selected Cell
injection-voxel-x = Voxel X##inject
injection-voxel-y = Voxel Y##inject
injection-voxel-z = Voxel Z##inject
move-camera-to-voxel = Move Camera to Voxel
injection-gas = Gas##inject
no-gas-registered = Gas: none registered
injection-amount = Amount (mol)##inject
injection-temperature = Temperature (K)##inject
inject-gas = Inject Gas##inject-action
ignition-volume = Volume (m³)
ignition-source-tooltip = Heats a very small volume to a high temperature for one tick, enough to ignite gas below its usual ignition temperature.
ignition-positive-temperature-volume-required = Ignition temperature and volume must be greater than zero.

message-project-add-gas = Added gas { $name } with ID { $id }.
message-project-remove-gas = Removed gas { $name }.
message-project-inject-gas-not-selected = No gas selected for injection.
message-project-inject-gas = Injected { $moles } moles of { $name } at ({ $pos }).
message-project-inject-gas-failed = Could not inject gas: { $message }
message-project-ignite-source-success = Ignited voxel ({ $pos }) of chunk { $chunk } at { $temperature } K.

simulation-new-gas-name = New Gas
message-gas-component-set = { $gas }: { $field } set to { $value }.
message-gas-component-added = Added { $component } to { $gas }.
message-gas-component-removed = Removed { $component } from { $gas }.

# Gas component sections and members, keyed like the configuration members in atmos_config.ftl with the
# gas-component- prefix.
gas-component-numos_gas_transport = Gas transport
gas-component-numos_gas_transport-diffusion-coefficient = Diffusion coefficient
    .tooltip = Effective diffusivity of this gas at the reference temperature and pressure in AtmosConfig. 0 turns diffusion off for this gas.
gas-component-numos_gas_transport-thermal-conductivity = Thermal conductivity
    .tooltip = Thermal conductivity of this gas at 300 K. The reaction stage uses it for the flame speed. 0 uses the default conductivity of the gas reaction settings.
gas-component-numos_gas_phase-change = Phase change
gas-component-numos_gas_phase-change-boiling-point = Boiling point
    .tooltip = Boiling temperature at the saturation reference pressure in AtmosConfig.
gas-component-numos_gas_phase-change-condensation-enabled = Condensation enabled
    .tooltip = Whether this gas takes part in the condensation model.
gas-component-numos_gas_phase-change-molar-enthalpy-of-vaporization = Vaporization enthalpy
    .tooltip = Molar enthalpy of vaporization that the condensation model uses.
