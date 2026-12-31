using Amazon.Lambda.Core;

// Assembly attribute to enable the Lambda JSON input serializer
[assembly: LambdaSerializer(typeof(Amazon.Lambda.Serialization.SystemTextJson.DefaultLambdaJsonSerializer))]