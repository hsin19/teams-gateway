# Layers inside a service

Each top-level folder of a service belongs to one layer and may only depend on layers below it. Folders in the same layer do not depend on each other.

| Layer      | Responsible for                                                                                | May depend on           |
| ---------- | ---------------------------------------------------------------------------------------------- | ----------------------- |
| Entry      | Takes requests from outside and turns them into calls inside                                   | Flows, components, data |
| Flows      | Joins components to get one thing done, including background services and the state they share | Components, data        |
| Components | Each minds one thing: connects one external system, or offers one capability                   | Data                    |
| Data       | The database                                                                                   | Nothing                 |

The root folder belongs to no layer. It only holds the composition (registering services and mapping endpoints, which may depend on anything) and the options (every layer may use them, and they depend on no folder).

Which folder belongs to which layer is defined in [`SourceConventionTests.cs`](../tests/TeamsGateway.RepoTests/SourceConventionTests.cs), and breaking it fails `task check`. A folder that is not listed counts as a component, so a new folder starts out under the strictest rule.

## Why

- **A component does not know who uses it**, so it can be tested and replaced on its own. Two components that have to work together do so in a flow. When a component needs something from a layer above, the caller passes it in as a parameter, or the component defines an interface that the upper layer implements.
- **No logic in the root folder**: a child namespace uses the types of its parent without a `using`, so the check could not see a component depending on it.
- **No shared folder such as `Models/`**: a type lives in the folder that owns it. In a place that takes anything and is open to everyone, moving a type there would be enough to get around the layers. Public DTOs are in `packages/TeamsGateway.Contracts`.
