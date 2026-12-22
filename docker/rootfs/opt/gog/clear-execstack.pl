#!/usr/bin/perl
# Fixes the GOG libraries so newer Linux versions can load them.
# It turns off the executable stack flag, which glibc 2.41 and newer reject.
use strict;
use warnings;

use constant { PT_GNU_STACK => 0x6474E551, PF_X => 1 };

my $path = shift or die "usage: clear-execstack.pl <library>\n";
open(my $fh, '+<:raw', $path) or die "$path: $!\n";

sub read_at {
    my ($offset, $length) = @_;
    seek($fh, $offset, 0) or die "$path: $!\n";
    my $got = read($fh, my $data, $length);
    die "$path: truncated\n" unless defined $got && $got == $length;
    return $data;
}

die "$path: not an ELF64 little-endian file\n" unless read_at(0, 6) eq "\x7FELF\x02\x01";

my $table = unpack('Q<', read_at(0x20, 8));
my ($entry_size, $count) = unpack('S<S<', read_at(0x36, 4));
for my $i (0 .. $count - 1) {
    my $entry = $table + $i * $entry_size;
    my ($type, $flags) = unpack('L<L<', read_at($entry, 8));
    next unless $type == PT_GNU_STACK && $flags & PF_X;
    seek($fh, $entry + 4, 0) or die "$path: $!\n";
    print {$fh} pack('L<', $flags & ~PF_X);
    print "[gog-import] Cleared executable-stack flag on $path\n";
}
close($fh) or die "$path: $!\n";
