import sys
from pathlib import Path

# Lets "import app" work when pytest is started from the backend folder or from the repo root.
sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
