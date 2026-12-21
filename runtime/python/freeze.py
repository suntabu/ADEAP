"""Register a coordinated development window for the editor or CLI."""
from pathlib import Path
from adapters.unity.freeze import freeze


if __name__=="__main__":
    import argparse
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("profile", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("--manifest", type=Path, help="Plan one task window using this group's current snapshot")
    args = parser.parse_args()
    print(freeze(args.profile.resolve(),args.output.resolve(),manifest=args.manifest.resolve() if args.manifest else None))
