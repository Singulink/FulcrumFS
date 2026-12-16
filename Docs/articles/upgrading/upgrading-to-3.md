<div class="article">

# Upgrading to 3.0

This guide covers upgrading an app from 2.x to 3.0.

## Read Before Upgrading

<!-- TODO(format-v3): what the guide and the changelog put first: the upgrade of a repository cannot be undone and Latest makes it without asking; take a volume image first and stop every version 2 reader; an app that serves variant files straight from the directory breaks -->

## Upgrading Your Repositories

<!-- TODO(format-v3): how a version 2 repository is converted in place when it is opened with Version3 or Latest, the order for repositories that several processes share, that a 3.x read-only instance reads a version 2 repository for fetches only, and that what the upgrade does not convert (entries of cleanup/ it does not recognise, and damaged delete journals once their lines are converted) is moved, unchanged, into upgrade-leftovers/ in the base directory for a person to look at, which nothing reads and which may be removed; link to Repository Format Versions -->

## What You Must Change

<!-- TODO(format-v3): every commit site (CommitAsync with the database commit, or the stage form), the required removal rule in place of DeleteMode and the delete delay, the resolver, housekeeping in place of CleanAsync and FileRepoCleaner, event handlers, the one transaction type, and the options that are new or removed (among them the pipeline's AliasWhenVariantSourceUnchanged, which goes, and ThrowWhenMainSourceUnchanged, which becomes UnchangedMainSourceMode, also as the parameter of ToPipeline); each with a link to its guide -->

## Behaviour You Will Notice

<!-- TODO(format-v3): the behaviour changes an app will notice, each in a sentence with a link: housekeeping runs by itself, dispose rolls back an unstaged transaction, deletions no longer wait on an add, retired variants have no grace period and their IDs can be added again at once, a variant is replaced with ReplaceVariantAsync, nothing is promoted when the source of an alias is retired (the data file stays while an alias names it), a variant whose pipeline makes no changes (or has no processors) is always stored as an alias of its source (so it has the path and the extension of its source rather than the extension its pipeline reported, the variants under it run against that source, a processor that changes the content but reports hasChanges false loses its output, and a FileSourceUnchangedException that a processor throws itself fails the add, where 2.x stored an alias if the option was set), adds are refused when the volume is short of space, and the others in the plan's list -->

## How Version 2 Worked

<!-- TODO(format-v3): a brief account of the 2.x format (the cleanup directory, its markers and the delete journals, format versions 1 and 2) and of the 2.x behaviour that the other articles no longer describe once they are updated for v3, since the site is not versioned -->

</div>
