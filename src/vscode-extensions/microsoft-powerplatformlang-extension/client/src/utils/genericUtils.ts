import { Uri } from "vscode";
import { unescape } from "querystring";
import { AccountInfo } from "../types";
import { CoreServicesClusterCategory, DefaultCoreServicesClusterCategory } from "../constants";

export const getClusterCategory = (accountInfo?: Partial<AccountInfo>): CoreServicesClusterCategory => {
  return accountInfo?.clusterCategory || DefaultCoreServicesClusterCategory;
};

export const blankToUndefined = (value?: string): string | undefined => value && value.trim() ? value : undefined;

/**
 * Checks if childUri is a child of parentUri, handling encoding differences
 */
export const isChildUri = (childUri: string, parentUri: string): boolean => {
  // Normalize both URIs to ensure consistent comparison
  const normalizedChild = unescape(childUri.toLowerCase());
  let normalizedParent = unescape(parentUri.toLowerCase());
  if (normalizedChild === normalizedParent) {
    return true;
  }
  if (!normalizedParent.endsWith('/')) {
    normalizedParent += '/';
  }
  return normalizedChild.startsWith(normalizedParent);
};

export const isSameUri = (left: Uri, right: Uri): boolean => {
  // Normalize both URIs to ensure consistent comparison
  const normalizedLeft = unescape(left.toString().toLowerCase());
  const normalizedRight = unescape(right.toString().toLowerCase());
  return normalizedLeft === normalizedRight;
};

/**
 * Parses a directory URI into its folder URI without a trailing slash.
 * @param directoryUri The directory URI, with or without a trailing slash.
 */
export const toFolderUri = (directoryUri: string): Uri => Uri.parse(directoryUri.replace(/\/$/, ''));
