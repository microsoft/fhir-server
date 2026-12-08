// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

namespace Microsoft.Health.Fhir.SqlServer.Features.Storage
{
    public static class FhirSqlErrorCodes
    {
        /// <summary>
        /// Constraint Violation.
        /// </summary>
        public const int ConstraintViolation = 547;

        /// <summary>
        /// Number of concurrent calls to MergeResources is above optimal.
        /// </summary>
        public const int MergeResourcesConcurrentCallsIsAboveOptimal = 50410;

        /// <summary>
        /// Surrogate ID collision. Not enough resources to perform the operation: limit on surrogate IDs per second reached.
        /// This is a transient error and retrying the operation may succeed.
        /// </summary>
        public const int SurrogateIdCollision = 50424;

        /// <summary>
        /// Client-side execution timeout.
        /// </summary>
        public const int ExecutionTimeout = -2;

        /// <summary>
        /// Lock request time out period exceeded.
        /// </summary>
        public const int LockTimeout = 1222;

        /// <summary>
        /// Transaction was chosen as a deadlock victim.
        /// </summary>
        public const int Deadlock = 1205;

        /// <summary>
        /// The distributed transaction was cancelled by the transaction coordinator (for example on timeout).
        /// </summary>
        public const int DistributedTransactionCancelled = 1206;
    }
}
