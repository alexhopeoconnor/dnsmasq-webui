# Disposable tooling image for the genuine-systemd installer acceptance test.
# QEMU, cloud-image seed tooling and SSH client live only inside this container.
# The container is not privileged, gets no host service sockets, and receives
# only the base-image cache, test inputs and an evidence directory as mounts.
FROM debian:bookworm-slim

RUN apt-get update \
 && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends \
      qemu-system-x86 \
      qemu-utils \
      openssh-client \
      cloud-image-utils \
      ca-certificates \
      curl \
      python3 \
 && rm -rf /var/lib/apt/lists/*

# The runner is mounted at run time so fixture edits do not require an image
# rebuild. This entrypoint exists only to fail clearly if it was forgotten.
COPY entrypoint.sh /usr/local/bin/vm-entrypoint
RUN chmod 0755 /usr/local/bin/vm-entrypoint
ENTRYPOINT ["/usr/local/bin/vm-entrypoint"]
