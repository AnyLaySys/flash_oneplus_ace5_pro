set -o pipefail
read_disk() {
    userdata=$(readlink -f /dev/block/by-name/userdata)
    sys=$(readlink -f "/sys/class/block/${userdata##*/}")
    test -f "$sys/partition"
    open_gpt "${sys%/*}"
    guid=$(gpt_field 56)
}
open_gpt() {
    diskpath=$1
    disk="/dev/block/${diskpath##*/}"
    sector=$(cat "$diskpath/queue/logical_block_size")
    test "$sector" = 4096
    signature=$(dd if="$disk" bs=1 skip="$sector" count=8 2>/dev/null)
    test "$signature" = 'EFI PART'
    set -- $(od -An -tu4 -j $((sector + 72)) -N 16 "$disk")
    test "$#" = 4
    test "$2" = 0
    first=$(od -An -tu8 -j $((sector + 40)) -N 8 "$disk")
    test "$1" -ge 2
    test "$first" -le "$((2147483647 / sector))"
    test "$1" -lt "$first"
    test "$4" -ge 128
    test "$(($4 % 128))" = 0
    test "$3" -le "$(( (first - $1) * sector / $4 ))"
    table=$(($1 * sector))
    entries=$3
    stride=$4
}
gpt_field() {
    dd if="$disk" bs=1 skip="$((sector + $1))" count=16 2>/dev/null | base64 | tr -d '\r\n'
}
identify_partition() {
    start=$(cat "$1/start")
    sectors=$(cat "$1/size")
    test "$(( (start | sectors) % 8 ))" = 0
    kernel=$(sed -n 's/^PARTUUID=//p' "$1/uevent" | tr A-F a-f)
    number=$(cat "$1/partition")
    test "$number" -ge 1
    test "$number" -le "$entries"
    offset=$((table + (number - 1) * stride))
    set -- $(od -An -tu8 -j $((offset + 32)) -N 16 "$disk")
    test "$#" = 2
    test "$1" = "$((start / 8))"
    test "$2" = "$(((start + sectors) / 8 - 1))"
    set -- $(od -An -tx1 -j $((offset + 16)) -N 16 "$disk")
    test "$#" = 16
    uuid="$4$3$2$1-$6$5-$8$7-$9${10}-${11}${12}${13}${14}${15}${16}"
    if test -n "$kernel" && test "$kernel" != "$uuid"; then
        echo "$disk partition $number: GPT / PARTUUID mismatch" >&2
        exit 1
    fi
}
read_partition() {
    path=$(readlink -f "/dev/block/by-name/$1")
    test -b "$path"
    sys="/sys/class/block/${path##*/}"
    test -f "$sys/partition"
    test "$(sed -n 's/^PARTNAME=//p' "$sys/uevent")" = "$1"
}
identify_target() {
    read_partition "$1"
    parent=$(readlink -f "$sys")
    open_gpt "${parent%/*}"
    identify_partition "$sys"
}
assert_target() {
    identify_target "$1"
    test "$path" = "$2"
    test "$uuid" = "$4"
    test "$(blockdev --getsize64 "$path")" -eq "$3"
    test "$((sectors * 512))" -eq "$3"
}
assert_device() {
    test "$(id -u)" = 0
    case "$slot" in a|b) ;; *) exit 1 ;; esac
    case "$directory" in /data/local/tmp/flash.????????) ;; *) exit 1 ;; esac
    test -d "$directory"
    test ! -L "$directory"
    model=$(getprop ro.product.vendor.model)
    test -n "$model" || model=$(getprop ro.product.odm.model)
    test -n "$model" || model=$(getprop ro.product.model)
    test "$model" = PKR110
    test "$(getprop ro.boot.slot_suffix)" = "_$slot"
    test "$(getprop ro.boot.flash.locked)" = 0
    test "$(getprop ro.boot.vbmeta.device_state)" = unlocked
    actual_serial=$(getprop ro.serialno)
    test -n "$actual_serial" || actual_serial=$(getprop ro.boot.serialno)
    test "$actual_serial" = "$serial"
    build=$(getprop ro.build.display.id)
    test -n "$build" || build=$(getprop ro.build.fingerprint)
    test "$build" = "$version"
}
