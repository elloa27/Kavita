#! /bin/bash

# Removed - This is causing issues for Synology users
## Set default UID and GID for Kavita but allow overrides
#PUID=${PUID:-0}
#PGID=${PGID:-0}
#
## Add Kavita group if it doesn't already exist
#if [[ -z "$(getent group "$PGID" | cut -d':' -f1)" ]]; then
#    groupadd -o -g "$PGID" kavita
#fi
#
## Add Kavita user if it doesn't already exist
#if [[ -z "$(getent passwd "$PUID" | cut -d':' -f1)" ]]; then
#    useradd -o -u "$PUID" -g "$PGID" -d /kavita kavita
#fi

# https://www.libvips.org/API/current/developer-checklist.html#linux-memory-allocator
JEMALLOC_PATH=$(ldconfig -p | grep -m1 'libjemalloc.so.2' | awk '{print $NF}')
if [ -n "$JEMALLOC_PATH" ]; then
    export LD_PRELOAD="$JEMALLOC_PATH"
else
    echo "jemalloc not found, using default allocator. This may cause increased memory usage"
fi

echo "Starting Kavita"

# Support Unraid / LinuxServer templates mounting /config instead of /kavita/config
if awk '$5 == "/config" {found=1} END {exit !found}' /proc/self/mountinfo && \
   ! awk '$5 == "/kavita/config" {found=1} END {exit !found}' /proc/self/mountinfo; then
    echo "Detected volume mount at /config; linking /kavita/config -> /config"
    rm -rf /kavita/config
    ln -s /config /kavita/config
fi

mkdir -p /kavita/config
if [ ! -f "/kavita/config/appsettings.json" ] && [ ! -f "/kavita/config/appsettings-init.json" ]; then
    echo "Initializing /kavita/config/appsettings.json from template..."
    cp /tmp/config/appsettings.json /kavita/config/appsettings.json
fi

ls -l "/kavita/config/appsettings.json" 2>/dev/null || true

exec ./Kavita

#if [[ "$PUID" -eq 0 ]]; then
#    # Run as root
#    ./Kavita
#else
#    # Set ownership on config dir if running non-root and current ownership is different
#    if [[ ! "$(stat -c %u /kavita/config)" = "$PUID" ]]; then
#        echo "Specified PUID differs from Kavita config dir ownership, updating permissions now..."
#        if [[ ! "$(stat -c %g /kavita/config)" = "$PGID" ]]; then
#            chown -R "$PUID":"$PGID" /kavita/config
#        else
#            chown -R "$PUID" /kavita/config
#        fi
#
#    elif [[ ! "$(stat -c %g /kavita/config)" = "$PGID" ]]; then
#        echo "Specified PGID differs from Kavita config dir ownership, updating permissions now..."
#        chgrp -R "$PGID" /kavita/config
#    fi
#
#    # Run as non-root user
#    su -l kavita -c ./Kavita
#fi
