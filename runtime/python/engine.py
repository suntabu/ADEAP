"""Execute the registered coordinated development window."""
import sys
from pathlib import Path

from adapters.unity.window import execute

if __name__ == "__main__":
    execute(Path(sys.argv[1]).resolve(), sys.argv[2])
