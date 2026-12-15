# Contributing to Numos

Thanks for contributing to Numos. A few things to note:

- Follow the `.editorconfig`. ReSharper rules are used extensively, so pay attention to your IDE's warnings and the
  surrounding code style.
- Comment what the code cannot say: invariants, units, ordering, and the reason behind a non-obvious choice. Every
  public API needs an XML doc comment.
- In your PR, explain what you changed and why. Mathematical derivations in LaTeX are appreciated.
- CI builds `Release` with `-warnaserror`, so build that way and run the tests ([Testing Numos](docs/testing.md))
  before you open a PR.
