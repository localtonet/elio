#!/usr/bin/env bash
# Makes a Kerberos domain of its own on a throwaway Debian or Ubuntu machine, with one user in it and an OpenSSH server
# that takes that user's ticket and nothing else, for the tests in SshdKerberosTests.cs. It writes over /etc/krb5.conf and
# /etc/krb5.keytab, so it is for a build machine or a container and never for a computer someone works at.
#
#   sudo bash tests/kerberos-domain.sh
#   echo ticket-password | kinit kerbuser
#   ELIO_TEST_KERBEROS=server.elio.test:2297:kerbuser dotnet test tests/Elio.Tests --filter FullyQualifiedName~SshdKerberosTests
set -euo pipefail

export DEBIAN_FRONTEND=noninteractive
apt-get update -qq
apt-get install -y -qq --no-install-recommends krb5-kdc krb5-admin-server krb5-user openssh-server > /dev/null

grep -q server.elio.test /etc/hosts || echo "127.0.0.1 server.elio.test" >> /etc/hosts

cat > /etc/krb5.conf << 'END'
[libdefaults]
  default_realm = ELIO.TEST
  dns_lookup_kdc = false
  dns_lookup_realm = false
  rdns = false
[realms]
  ELIO.TEST = {
    kdc = 127.0.0.1
    admin_server = 127.0.0.1
  }
[domain_realm]
  .elio.test = ELIO.TEST
END

mkdir -p /etc/krb5kdc /var/lib/krb5kdc /run/sshd
cat > /etc/krb5kdc/kdc.conf << 'END'
[kdcdefaults]
  kdc_ports = 88
[realms]
  ELIO.TEST = {
    database_name = /var/lib/krb5kdc/principal
    key_stash_file = /etc/krb5kdc/stash
  }
END

# The passwords are no secrets: the domain lives as long as this machine, and only answers on it.
[ -f /var/lib/krb5kdc/principal ] || kdb5_util create -s -r ELIO.TEST -P throwaway-master-password > /dev/null
kadmin.local -q "addprinc -pw ticket-password kerbuser" > /dev/null
kadmin.local -q "addprinc -randkey host/server.elio.test" > /dev/null
rm -f /etc/krb5.keytab
kadmin.local -q "ktadd -k /etc/krb5.keytab host/server.elio.test" > /dev/null
pgrep -x krb5kdc > /dev/null || krb5kdc

id kerbuser > /dev/null 2>&1 || useradd --create-home --shell /bin/bash kerbuser

# sshd takes an account without a password for a locked one, and turns its owner away whatever they show.
echo "kerbuser:$(head -c 24 /dev/urandom | base64)" | chpasswd

# Without the strict check sshd takes a ticket for any name it holds a key for, and not only for the machine's own, which
# is whatever the build machine happens to be called.
ssh-keygen -A > /dev/null
cat > /etc/ssh/sshd_kerberos << 'END'
Port 2297
ListenAddress 127.0.0.1
PidFile /run/sshd-kerberos.pid
GSSAPIAuthentication yes
GSSAPIStrictAcceptorCheck no
PasswordAuthentication no
KbdInteractiveAuthentication no
PubkeyAuthentication no
UsePAM no
Subsystem sftp internal-sftp
END
[ -f /run/sshd-kerberos.pid ] && kill "$(cat /run/sshd-kerberos.pid)" 2> /dev/null && sleep 1
/usr/sbin/sshd -f /etc/ssh/sshd_kerberos

echo "ELIO.TEST is up, and server.elio.test:2297 takes its tickets"
