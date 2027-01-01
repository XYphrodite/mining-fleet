#!/bin/bash
set -euo pipefail
export PATH=/usr/sbin:/usr/bin:/sbin:/bin
umask 077

fail() { printf '%s\n' "$*" >&2; exit 1; }

if [[ $# == 1 && $1 == --install ]]; then
    [[ $EUID == 0 && ${SUDO_GID:-} =~ ^[1-9][0-9]*$ && ${SUDO_USER:-} =~ ^[a-z_][a-z0-9_-]*$ && $SUDO_USER != root ]] || fail 'From the agent account, run: sudo bash ./mining-fleet-hugepages.sh --install'
    rule=$(mktemp /etc/sudoers.d/.mining-fleet-hugepages.XXXXXX)
    trap 'rm -f -- "$rule"' EXIT
    printf '%s ALL=(root) NOPASSWD: /usr/local/sbin/mining-fleet-hugepages ""\n' "$SUDO_USER" > "$rule"
    chmod 0440 "$rule"
    visudo -c -f "$rule"
    install -o root -g root -m 0755 -- "${BASH_SOURCE[0]}" /usr/local/sbin/mining-fleet-hugepages
    mv -fT -- "$rule" /etc/sudoers.d/mining-fleet-hugepages
    printf 'Huge Pages helper installed for %s. No system settings changed.\n' "$SUDO_USER"
    exit 0
fi

[[ $# == 0 && $EUID == 0 && ${SUDO_GID:-} =~ ^[1-9][0-9]*$ ]] || fail 'Run via the restricted sudo rule as the unprivileged agent account.'

pages=1280
gid=$SUDO_GID
config=/etc/sysctl.d/90-xmrig-hugepages.conf
exec 9>/run/mining-fleet-hugepages.lock
flock -n 9 || fail 'Another Huge Pages operation is already running.'

old_pages=$(sysctl -n vm.nr_hugepages)
old_gid=$(sysctl -n vm.hugetlb_shm_group)
(( old_pages <= pages )) || fail 'Existing Huge Pages reserve is larger; refusing to shrink it.'
(( old_gid == 0 || old_gid == gid )) || fail 'Huge Pages are already assigned to another group.'
page_kib=$(awk '$1 == "Hugepagesize:" {print $2}' /proc/meminfo)
[[ $page_kib == 2048 ]] || fail 'This profile needs 2 MiB Huge Pages.'
if (( old_pages < pages )); then
    available=$(awk '$1 == "MemAvailable:" {print $2}' /proc/meminfo)
    [[ $available =~ ^[0-9]+$ ]] || fail 'Could not read available RAM.'
    (( available >= (pages - old_pages) * page_kib + 2097152 )) || fail 'Not enough available RAM for the reserve plus 2 GiB headroom.'
fi

staged=$(mktemp /etc/sysctl.d/.mining-fleet-hugepages.XXXXXX)
changed=0
committed=0
cleanup() {
    if (( changed && !committed )); then
        sysctl -qw "vm.nr_hugepages=$old_pages" "vm.hugetlb_shm_group=$old_gid" || printf 'Could not restore the previous settings.\n' >&2
    fi
    rm -f -- "$staged"
}
trap cleanup EXIT
trap 'exit 1' HUP INT TERM
printf 'vm.hugetlb_shm_group = %s\nvm.nr_hugepages = %s\n' "$gid" "$pages" > "$staged"
chmod 0644 "$staged"
changed=1
sysctl -qw "vm.hugetlb_shm_group=$gid" "vm.nr_hugepages=$pages"
[[ $(sysctl -n vm.nr_hugepages) == "$pages" && $(sysctl -n vm.hugetlb_shm_group) == "$gid" ]] || fail 'Linux did not apply the complete Huge Pages profile.'
mv -fT -- "$staged" "$config"
committed=1
