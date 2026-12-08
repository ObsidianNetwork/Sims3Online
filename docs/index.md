---
title: Home
hide:
  - navigation
  - toc
---

<div class="docs-home" markdown="1">
<div class="docs-hero" markdown="1">

<div class="docs-hero__copy" markdown="1">

# Sims3Online docs

Build, run, and understand an experimental multiplayer project for **The Sims 3**. The host
runs shared gameplay. Clients send player input, show the host's results, and can play local cosmetic idles.

New to the project? The [Sims3Online home page](https://sims3online.dev/) explains what it is and where it stands.

!!! note "Naming compatibility"
    The project is branded **Sims3Online**. Solution, project, assembly, namespace, and
    environment-variable identifiers (`SimsOnline.sln`, `SimsOnlineServerHostMod`,
    `SimsOnline.Client`, `SimsOnline.Protocol`, `SIMSONLINE_*`) retain `SimsOnline*` for
    compatibility.

[Start with the Quickstart](project/quickstart.md){ .md-button .md-button--primary }
[Choose a runtime](project/runtime-modes.md){ .md-button }

</div>

<div class="docs-hero__art" aria-hidden="true" markdown="1">

![](assets/sims-online-512.png){ .docs-hero__mark width="240" height="240" }

</div>
</div>

## What are you working on?

<div class="docs-paths" markdown="1">

- [**Build and run**](development.md)

    Set up a clean checkout, build the controller and client, and prepare a local development session.

- [**Test and troubleshoot**](testing.md)

    Pick the right test for a change and learn what the result verifies.

- [**Understand the architecture**](architecture.md)

    Follow commands to the authoritative simulator and state back to each client.

</div>

!!! warning "Development software"
    Feature coverage is incomplete. The current network protocol has no authentication or
    encryption. Use a trusted network and review the [security guidance](security.md) and
    [current status](status.md) before hosting a session.

## Browse the reference

<div class="docs-reference" markdown="1">

<div markdown="1">

### Runtime and operations

- [Engineering guides](guides/index.md) and [tooling](tooling.md)
- [Server command line](server-cli.md) and [troubleshooting](troubleshooting.md)
- [Simulation](simulation-reference/index.md) and [client presentation](presentation/index.md)
- [Data, persistence, and world time](data-and-persistence/index.md)
- [Architecture deep dive](architecture-deep-dive/index.md)

</div>

<div markdown="1">

### Protocol and project

- [Network protocol](protocol.md) and [local bridge formats](bridge-and-formats.md)
- [Component reference](components.md) and [code reference](code-reference/index.md)
- [Design records](design/index.md) and [current status](status.md)
- [Project guide](project/index.md) and [documentation coverage](project/documentation-coverage.md)
- [FAQ](faq.md), [glossary](glossary.md), and [contributing](contributing.md)

</div>
</div>

## Contributors & community

Sims3Online is led by **Jordan** ([@Jordanmuss99](https://github.com/Jordanmuss99)) at
[Obsidian Network](https://obsidiannetwork.au), an Australian game server hosting provider.
Sims3Online is self-hosted MIT free software and does not require an Obsidian Network account. Full
commit history and credits live on the
[GitHub contributors graph](https://github.com/ObsidianNetwork/Sims3Online/graphs/contributors).

!!! info "Community Discord"
    Testing a build or investigating a desync? Join the [Sims3Online Discord](https://discord.gg/RfsVFVCS5j)
    or open a thread in [GitHub Discussions](https://github.com/ObsidianNetwork/Sims3Online/discussions).
    See [Contributing](contributing.md) before sending patches.

<div class="docs-reference" markdown="1">

<div markdown="1">

### Community

- [Sims3Online Discord](https://discord.gg/RfsVFVCS5j) for test sessions and development chat
- [GitHub Discussions](https://github.com/ObsidianNetwork/Sims3Online/discussions) and [issue tracker](https://github.com/ObsidianNetwork/Sims3Online/issues)
- [Contributing guide](contributing.md) and [security policy](security.md)

</div>

<div markdown="1">

### Maintainer & contributors

- Led by **Jordan** ([@Jordanmuss99](https://github.com/Jordanmuss99)) at [Obsidian Network](https://obsidiannetwork.au)
- [Contributors graph](https://github.com/ObsidianNetwork/Sims3Online/graphs/contributors) and [MIT License](https://github.com/ObsidianNetwork/Sims3Online/blob/main/LICENSE)
- Free open-source software with zero paywalled builds; optional support via [GitHub Sponsors (@Jordanmuss99)](https://github.com/sponsors/Jordanmuss99), [ObsidianNetwork](https://github.com/sponsors/ObsidianNetwork), or [Ko-fi](https://ko-fi.com/jordanmuss)

</div>
</div>
</div>
