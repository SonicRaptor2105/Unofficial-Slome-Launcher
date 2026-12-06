import argparse
import logging
import sys
from src import *

HOME.mkdir(parents=True, exist_ok=True) #Ensure the Unofficial Slome Launcher dir exists

parser = argparse.ArgumentParser()
parser.add_argument("--verbose", action="store_true", help="Turn on verbose logging")
sys.excepthook = handleException

if __name__ == "__main__":
    args = parser.parse_args()
    if args.verbose:
        LOGGER.setLevel(logging.DEBUG)
    
    launcher = Launcher()
    launcher.mainloop()