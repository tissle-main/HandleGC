//Runtime state is global (address spaces, globals), so runtime tests must not run in parallel
[assembly: CollectionBehavior(DisableTestParallelization = true)]
