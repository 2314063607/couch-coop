// Same-origin marker for catalog downloads owned by precache. The network wrapper must not count these
// as realtime demand or persist their response before precache has checked length/hash.
export const PRECACHE_REQUEST_HEADER = "X-CouchCoop-Precache";
export const PRECACHE_REQUEST_VALUE = "1";

export function hasPrecacheRequestMarker(request: Request): boolean {
  return request.headers.get(PRECACHE_REQUEST_HEADER) === PRECACHE_REQUEST_VALUE;
}
