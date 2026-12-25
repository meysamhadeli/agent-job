#!/bin/sh
set -e

# Start a virtual display for visible Chrome sessions and run the API in front of it.
Xvfb :99 -screen 0 1920x1080x24 -nolisten tcp &
export DISPLAY=:99

exec dotnet AgentJob.Api.dll
