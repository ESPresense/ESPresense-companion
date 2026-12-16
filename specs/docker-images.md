# Docker Hub authentication

For both unreleased and release images, log in to Docker Hub with the
release environment's existing username and token before setting up QEMU
and Buildx. Both setup steps pull images themselves. Waiting until push
time leaves those pulls subject to anonymous limits on shared runners.

For example, a same-repository pull request logs in before pulling
`tonistiigi/binfmt` and starting the BuildKit builder. A fork pull request
skips the image job because it has no access to the publishing credentials.

An HTTP 429 indicates rate limiting. Authentication does not guarantee
that the registry will accept every request.
