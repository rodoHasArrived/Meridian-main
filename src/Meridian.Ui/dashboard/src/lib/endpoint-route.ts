export function pathSegment(value: string, name: string): string {
  const trimmed = value.trim();
  if (!trimmed) {
    throw new Error(`Cannot build Meridian API endpoint: ${name} is required.`);
  }

  return encodeURIComponent(trimmed);
}

export function routeWithParam(route: string, paramName: string, value: string): string {
  const encodedValue = pathSegment(value, paramName);
  const simplePlaceholder = `{${paramName}}`;
  if (route.includes(simplePlaceholder)) {
    return route.replace(simplePlaceholder, encodedValue);
  }

  return route.replace(new RegExp(`\\{${paramName}:[^}]+\\}`, "g"), encodedValue);
}
