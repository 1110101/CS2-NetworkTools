<h1 align="center">
  <img src=".github/ai-generated-fork.svg" alt="AI GENERATED FORK" width="900"><br>
  AI GENERATED FORK of Network Tools for Cities: Skylines II
</h1>

> [!WARNING]
> **Do not use this fork. Use the original:** [lucarager/CS2-NetworkTools](https://github.com/lucarager/CS2-NetworkTools), on [Paradox Mods](https://mods.paradoxplaza.com/mods/133736/Windows).

This is an unofficial fork of [lucarager/CS2-NetworkTools](https://github.com/lucarager/CS2-NetworkTools). It is not affiliated with, endorsed by, or supported by the original author or its contributors, and it is not published on Paradox Mods.

The fork exists to try out the features the original lists as "coming soon". They are on the `main` branch:

| Feature | Where the code comes from |
| --- | --- |
| Slide Node | Written for this fork by an AI (Claude). |
| Smooth Curve | Open upstream pull request [#79](https://github.com/lucarager/CS2-NetworkTools/pull/79) by its author, merged unchanged. |
| Loop | Open upstream pull request [#78](https://github.com/lucarager/CS2-NetworkTools/pull/78) by its author, merged unchanged, then extended by an AI (Claude), see below. |

Additions to the Connect tool, all written by an AI (Claude):

- A rotation handle for the start and end direction in every mode, and optional free control points for the two curve modes.
- Loop ends that leave and join a road along its edge and are tied to the road where the arc touches it, at the road's height.
- Handles to slide a Loop's start and end along their roads and to move where it comes off the road.
- A radius field in meters, with a radius that can go below what the picked nodes would allow.
- "Oval" and "Flatten" for the single-arc shapes, and "Hug Roads", which flattens and widens a direct ramp until it passes the roads in its corner, such as the inner loop of a cloverleaf.
- The Loop panel keeps its shape and settings between uses.

"AI generated" refers to everything this fork adds on top of the two pull requests: the Slide Node tool, the Connect additions, the merges and this README. It has only been tried casually in the game and has no test coverage beyond what the original has. It can break your save.

Please do not report problems with this fork to the original project.

## License

MIT, as in the original. [LICENSE.txt](LICENSE.txt) and the copyright notices in the source files are unchanged and remain with their respective authors. The changes made in this fork are released under the same license.
